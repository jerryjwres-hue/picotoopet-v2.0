"""Hosted Windows candidate only. Exercise the installed WPF EXE, not a linked test host.

This script never terminates a process. A timeout fails the CI job and leaves the
disposable session to Actions; an ACCEPTED message is not an install permit.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time
from collections.abc import Mapping
from pathlib import Path

MODE = "--maintenance-exit"
APP = "Picotoo Pet AI.exe"
MARK = "PICOTOOPET_MAINTENANCE_EXIT="
POLICY_NAME = "maintenance-exit-policy.v1"
POLICY_ALLOW = b"PICOTOOPET_MAINTENANCE_EXIT_V1=ENABLED"
POLICY_DENY = b"PICOTOOPET_MAINTENANCE_EXIT_V1=DISABLED"
REPO = "jerryjwres-hue/picotoopet-v2.0"
BRANCH = "fix/p0-delivery-replay-verify-readiness-20261217"
CANDIDATE_BRANCH = "validation/r4-ui-preview-candidate-20261224"
CANDIDATE_REF = "refs/heads/" + CANDIDATE_BRANCH
CANDIDATE_WORKFLOW_REF = REPO + "/.github/workflows/windows-ui-preview-release.yml@" + CANDIDATE_REF
OFFLINE_CANDIDATE_BRANCH = "validation/r5-offline-editorial-ui-preview-20261224"
PLAYER_CANDIDATE_BRANCH = "validation/r7-offline-editorial-player-20261224"
WORKLIST_CANDIDATE_BRANCH = "validation/r8-offline-editorial-project-worklist-20261224"
PREPARED_DIRECTOR_CANDIDATE_BRANCH = "validation/r9-prepared-director-integrated-candidate-20261225"
MANUAL_CANDIDATE_BRANCHES = (CANDIDATE_BRANCH, OFFLINE_CANDIDATE_BRANCH, PLAYER_CANDIDATE_BRANCH, WORKLIST_CANDIDATE_BRANCH, PREPARED_DIRECTOR_CANDIDATE_BRANCH)


def require(ok: bool, reason: str) -> None:
    if not ok:
        raise RuntimeError(reason)


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def digest(path: Path) -> str | None:
    if not path.is_file():
        return None
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check_result(code: int, out: bytes, expected: str) -> None:
    lines = out.decode("utf-8-sig", errors="replace").strip().splitlines()
    require(lines == [MARK + expected], f"INVALID_RECEIPT_EXPECTED_{expected}")
    require((code == 0) == (expected == "ACCEPTED"), f"INVALID_EXIT_CODE_{expected}")


def native(argv: list[str], cwd: Path, seconds: int, env: dict[str, str] | None = None):
    # Unlike run(timeout=...) or Popen as a context manager, do not kill or
    # wait indefinitely on timeout. Report one bounded, unsuccessful attempt.
    with tempfile.TemporaryFile() as out, tempfile.TemporaryFile() as err:
        proc = subprocess.Popen(
            argv,
            cwd=cwd,
            env=env,
            stdin=subprocess.DEVNULL,
            stdout=out,
            stderr=err,
            creationflags=subprocess.CREATE_NO_WINDOW,
        )
        code = proc.wait(timeout=seconds)
        out.seek(0)
        # Only fixed ASCII receipts and installer failure codes are needed; no logs exported.
        return code, out.read(131072)


def processes() -> list[dict]:
    # Exact fixed application only. Never use process names alone as positive attribution.
    query = (
        "$ErrorActionPreference='Stop';"
        "$p=@(Get-CimInstance Win32_Process -Filter \"Name='Picotoo Pet AI.exe'\" | "
        "Select-Object ProcessId,ParentProcessId,ExecutablePath,"
        "@{Name='Worker';Expression={$_.CommandLine -match '--p0-media-worker\\s*$'}});"
        "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);"
        "ConvertTo-Json -InputObject $p -Compress"
    )
    code, raw = native(
        ["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command", query], Path.cwd(), 15
    )
    require(code == 0, "PROCESS_INSPECTION_FAILED")
    result = json.loads(raw.decode("utf-8-sig"))
    require(isinstance(result, list), "PROCESS_INSPECTION_INVALID")
    return result


def require_hosted_context(platform: str, env: Mapping[str, str]) -> None:
    # Existing PR #371 admission remains exact; the new candidate is a distinct
    # real manual run, never a fabricated PR event. Neither permits a local run.
    old_pr = (
        env.get("GITHUB_HEAD_REF") == BRANCH
        and env.get("GITHUB_EVENT_NAME") == "pull_request"
    )
    new_dispatch = (
        env.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
        and not env.get("GITHUB_HEAD_REF")
        and any(
            env.get("GITHUB_REF") == "refs/heads/" + branch
            and env.get("GITHUB_REF_NAME") == branch
            and env.get("GITHUB_WORKFLOW_REF") == REPO + "/.github/workflows/windows-ui-preview-release.yml@refs/heads/" + branch
            and env.get("PICOTOO_SOURCE_REF") == branch
            for branch in MANUAL_CANDIDATE_BRANCHES
        )
    )
    require(
        platform == "win32"
        and env.get("GITHUB_ACTIONS") == "true"
        and env.get("RUNNER_ENVIRONMENT") == "github-hosted"
        and env.get("RUNNER_OS") == "Windows"
        and env.get("GITHUB_REPOSITORY") == REPO
        and (old_pr or new_dispatch),
        "DISPOSABLE_ACTIONS_ONLY",
    )


def require_hosted_event(
    env: Mapping[str, str], event: dict, checked_out_head: str | None
) -> None:
    if env.get("GITHUB_EVENT_NAME") == "pull_request":
        # Preserve the original exact PR event criteria unchanged.
        require(
            event.get("number") == 371
            and event["pull_request"]["head"]["repo"]["full_name"] == REPO
            and event["pull_request"]["head"]["sha"] == env["PICOTOO_SOURCE_HEAD_SHA"],
            "ISOLATED_CANDIDATE_ONLY",
        )
        return
    sha = env.get("GITHUB_SHA", "")
    repository = event.get("repository")
    branch = env.get("GITHUB_REF_NAME", "")
    require(
        env.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
        and isinstance(repository, dict)
        and repository.get("full_name") == REPO
        and branch in MANUAL_CANDIDATE_BRANCHES
        and event.get("ref") in (branch, "refs/heads/" + branch)
        and "pull_request" not in event
        and re.fullmatch(r"[0-9a-f]{40}", sha) is not None
        and env.get("PICOTOO_SOURCE_HEAD_SHA") == sha
        and env.get("GITHUB_WORKFLOW_SHA") == sha
        and checked_out_head == sha,
        "ISOLATED_CANDIDATE_ONLY",
    )


def hosted() -> None:
    require_hosted_context(sys.platform, os.environ)
    event = read_json(Path(os.environ["GITHUB_EVENT_PATH"]))
    actual_head = None
    if os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch":
        # Probe the actual disposable checkout rather than trusting a caller-supplied SHA.
        actual_head = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], text=True, encoding="ascii", timeout=10
        ).strip()
    require_hosted_event(os.environ, event, actual_head)


def fixture_draft(pid: int, *, add: bool) -> None:
    # Hosted test input only: touch the goal textbox in *our spawned window*;
    # no click, submit, tray manipulation or arbitrary foreground control.
    expected, replacement = (
        ("", "ci-maintenance-unsaved-draft") if add else ("ci-maintenance-unsaved-draft", "")
    )
    query = (
        "$ErrorActionPreference='Stop';"
        "Add-Type -AssemblyName UIAutomationClient;Add-Type -AssemblyName UIAutomationTypes;"
        f"$p=Get-Process -Id {int(pid)} -ErrorAction Stop;"
        "$deadline=[DateTime]::UtcNow.AddSeconds(8);"
        "do{$p.Refresh();if($p.MainWindowHandle.ToInt64() -ne 0){break};"
        "Start-Sleep -Milliseconds 150}while([DateTime]::UtcNow -lt $deadline);"
        "$win=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle);"
        "$cond=[Windows.Automation.PropertyCondition]::new("
        "[Windows.Automation.AutomationElement]::AutomationIdProperty,'GoalObjectiveTextBox');"
        "$el=$win.FindFirst([Windows.Automation.TreeScope]::Descendants,$cond);"
        "if($null -eq $el){throw 'TEST_DRAFT_FIELD_NOT_FOUND'};"
        "$v=$el.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern);"
        f"if($v.Current.Value -cne '{expected}'){{throw 'TEST_DRAFT_WRONG_CONTENT'}};"
        f"$v.SetValue('{replacement}');"
        f"if($v.Current.Value -cne '{replacement}'){{throw 'TEST_DRAFT_NOT_OBSERVED'}}"
    )
    code, _ = native(
        ["powershell.exe", "-STA", "-NoProfile", "-NonInteractive", "-Command", query],
        Path.cwd(),
        20,
    )
    require(code == 0, "CANNOT_VERIFY_SYNTHETIC_DRAFT")


def launch_and_exit(exe: Path, *, assert_blocked_install) -> None:
    # No redirected pipe inherited by the long-lived GUI; never synthesize a mouse/key action.
    gui = subprocess.Popen(
        [str(exe)],
        cwd=exe.parent,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    end = time.monotonic() + 35
    while True:
        require(gui.poll() is None, "GUI_DID_NOT_REMAIN_RUNNING")
        rows = processes()
        children = [
            r
            for r in rows
            if r["ParentProcessId"] == gui.pid
            and r["Worker"] is True
            and Path(r["ExecutablePath"]) == exe
        ]
        if len(children) == 1 and len(rows) == 2:
            break
        require(time.monotonic() < end, "UNIQUE_SAME_EXE_CHILD_ABSENT")
        time.sleep(0.3)
    assert_blocked_install()
    require(gui.poll() is None, "REFUSAL_STOPPED_GUI")
    fixture_draft(gui.pid, add=True)
    code, out = native([str(exe), MODE], exe.parent, 20)
    check_result(code, out, "BUSY")
    require(gui.poll() is None and len(processes()) == 2, "BUSY_KILLED_PROCESS")
    fixture_draft(gui.pid, add=False)  # Verifies the same synthetic text survived the refusal.
    code, out = native([str(exe), MODE], exe.parent, 20)
    check_result(code, out, "ACCEPTED")
    end = time.monotonic() + 75
    while processes():
        require(time.monotonic() < end, "DRAIN_TIMEOUT_NO_INSTALL")
        time.sleep(0.3)
    require(gui.wait(timeout=3) == 0, "GUI_SHUTDOWN_NOT_CLEAN")


def run() -> None:
    hosted()
    require(not processes(), "RUNNER_NOT_EMPTY")
    temp = Path(os.environ["RUNNER_TEMP"]).resolve()
    root = Path(tempfile.mkdtemp(prefix="p0-maint-exit-", dir=temp))
    packages = [p for p in (temp / "p0-packed-bootstrap-check").iterdir() if p.is_dir()]
    require(len(packages) == 1, "EXPECTED_ONE_UNPACKED_PREVIEW")
    pkg = packages[0]
    manifest = read_json(pkg / "release-manifest.json")
    require(
        manifest["source_head"] == os.environ["PICOTOO_SOURCE_HEAD_SHA"]
        and manifest["validation_scope"] == "windows-ui-preview"
        and manifest["native_ci_verified"] is True
        and manifest["p0_hold_aware"] is True
        and manifest["user_install_allowed"] is True,
        "UNQUALIFIED_PAYLOAD",
    )
    entries = [e for e in manifest["files"] if e["path"] == APP]
    require(len(entries) == 1, "EXPECTED_ONE_MAIN_EXE")
    exe_hash = entries[0]["sha256"]
    require(digest(pkg / "payload" / APP) == exe_hash, "PACKAGED_BINARY_HASH_MISMATCH")

    gate = (
        Path(os.environ["LOCALAPPDATA"]) / "PicotooPetV2/MediaWorker/v1/three-shot-acceptance.json"
    )
    armed = Path(str(gate) + ".armed")
    require(read_json(gate)["mode"] == "hold" and armed.stat().st_size > 0, "HOLD_REQUIRED")
    before_hold = (digest(gate), digest(armed))

    data = root / "app"
    desktop = root / "Desktop"
    desktop.mkdir()
    appdata = root / "AppData/Roaming"
    appdata.mkdir(parents=True)
    install_env = dict(os.environ, APPDATA=str(appdata))
    current, previous = data / "current_version.json", data / "previous_version.json"
    policy = data / POLICY_NAME

    def script(name: str, args: list[str]):
        return native(
            [
                "pwsh.exe",
                "-NoProfile",
                "-NonInteractive",
                "-File",
                str(pkg / name),
                "-DataRoot",
                str(data),
                "-DesktopDirectory",
                str(desktop),
                "-SuppressReportOpen",
                *args,
            ],
            pkg,
            150,
            install_env,
        )

    install = "Install-Phase2Prebuilt.ps1"
    verify = "Verify-Phase2Prebuilt.ps1"
    activation = ["-ActivationSelfTest"]
    code, _ = script(install, activation)
    require(
        code == 0 and (not policy.exists() or policy.read_bytes() == POLICY_DENY),
        "FRESH_INSTALL_NOT_OFF_BY_DEFAULT",
    )
    code, _ = script(install, activation + ["-EnableUnattendedMaintenanceExit"])
    require(code == 0, "EXPLICIT_OPT_IN_INSTALL_FAILED")
    pointer = read_json(current)
    require(
        policy.read_bytes() == POLICY_ALLOW and pointer["version"] == manifest["version"],
        "OPT_IN_NOT_RECORDED",
    )
    exe = (data / "versions" / manifest["version"] / APP).resolve()
    require(
        Path(pointer["executable"]).resolve() == exe and digest(exe) == exe_hash,
        "INSTALLED_BINARY_HASH_MISMATCH",
    )
    pointers = (digest(current), digest(previous))
    require(not processes(), "ACTIVATION_SELF_TEST_LEFT_HOST")
    code, out = native([str(exe), MODE, "unexpected"], exe.parent, 20)
    check_result(code, out, "INVALID")
    code, out = native([str(exe), MODE], exe.parent, 20)
    check_result(code, out, "UNAVAILABLE")
    require(not processes(), "HEADLESS_COMMAND_STARTED_A_HOST")

    def blocked() -> None:
        code, output = script(install, activation)
        require(
            code != 0 and b"P0_PREVIEW_EXISTING_GUI_OR_WORKER_RUNNING" in output,
            "ACTIVE_PACKAGE_INSTALL_NOT_REFUSED",
        )
        require((digest(current), digest(previous)) == pointers, "REFUSAL_CHANGED_POINTERS")
        require(policy.read_bytes() == POLICY_ALLOW, "REFUSAL_CHANGED_POLICY")

    launch_and_exit(exe, assert_blocked_install=blocked)
    require((digest(current), digest(previous)) == pointers, "EXIT_CHANGED_POINTERS")
    require((digest(gate), digest(armed)) == before_hold, "EXIT_CHANGED_HOLD")
    # Only after independent process absence. Ordinary official installer must preserve
    # the earlier explicit opt-in; do not install from inside the exit protocol.
    code, _ = script(install, activation)
    require(
        code == 0 and policy.read_bytes() == POLICY_ALLOW,
        "ORDINARY_INSTALL_DID_NOT_PRESERVE_OPT_IN",
    )
    code, _ = script(verify, ["-OfflinePackageOnly"])
    require(code == 0, "OFFLINE_PACKAGE_VERIFY_FAILED")
    code, _ = script(install, activation + ["-DisableUnattendedMaintenanceExit"])
    require(
        code == 0 and policy.read_bytes() == POLICY_DENY,
        "EXPLICIT_OPT_OUT_FAILED",
    )
    require(digest(previous) == pointers[1], "SAME_VERSION_REPLACED_REAL_ROLLBACK_POINTER")
    require(
        not processes() and (digest(gate), digest(armed)) == before_hold,
        "FINAL_PROCESS_OR_HOLD_MISMATCH",
    )
    print(
        f"PACKAGED_MAINTENANCE_EXIT=PASS; SOURCE={manifest['source_head']}; EXE_SHA256={exe_hash}; "
        "GUI_WORKER_STOPPED=PASS; OFFLINE_VERIFY=PASS; DEVICE_AND_REAL_GPU=UNVERIFIED"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.parse_args()
    run()
