from __future__ import annotations

import re
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]

# Control Center moved its manual default to hosted Windows in bcdad837.
# Preserve the explicit self-hosted choice, the other reviewed defaults, and
# the automatic hosted fallbacks rather than changing any workflow.
WORKFLOWS = {
    ".github/workflows/windows-control-center-ci.yml": (
        "picotoopet-windows-release",
        "windows-2025",
        "windows-2025",
        "'windows-2025'",
    ),
    ".github/workflows/windows-phase2-release.yml": (
        "picotoopet-windows-release",
        "windows-2025",
        "picotoopet-windows-release",
        "'windows-2025'",
    ),
    ".github/workflows/macos-core-slice-b-ci.yml": (
        "picotoopet-macos-arm64-release",
        "macos-15",
        "picotoopet-macos-arm64-release",
        "matrix.runner",
    ),
    ".github/workflows/macos-worker-slice-c-ci.yml": (
        "picotoopet-macos-arm64-release",
        "macos-15",
        "picotoopet-macos-arm64-release",
        "'macos-15'",
    ),
}

R9_MAC_CORE_REF = "refs/heads/validation/r9-prepared-director-integrated-candidate-20261225"


def test_manual_dispatch_preserves_reviewed_defaults_and_native_fallbacks() -> None:
    """Keep both manual choices, reviewed defaults, and exact hosted automatic gates."""

    for relative, (self_hosted, github_hosted, manual_default, fallback) in WORKFLOWS.items():
        source = (ROOT / relative).read_text(encoding="utf-8")

        assert "workflow_dispatch:" in source
        matches = re.findall(r"(?m)^ {6}runner_target:\n((?:^ {8}[^\n]*\n)+)", source)
        assert len(matches) == 1, relative
        runner_input = matches[0]
        assert re.findall(r"(?m)^ {8}default: ([^\n]+)$", runner_input) == [manual_default], relative
        assert re.findall(r"(?m)^ {8}type: ([^\n]+)$", runner_input) == ["choice"], relative
        assert re.findall(r"(?m)^ {8}required: ([^\n]+)$", runner_input) == ["true"], relative
        assert re.findall(r"(?m)^ {10}- ([^\n]+)$", runner_input) == [self_hosted, github_hosted], relative

        selection = f"github.event_name == 'workflow_dispatch' && inputs.runner_target || {fallback}"
        if relative == ".github/workflows/macos-core-slice-b-ci.yml":
            # Only the exact R9 evaluation ref is always hosted; the legacy
            # manual choice and automatic arm64 matrix remain unchanged.
            selection = f"github.ref == '{R9_MAC_CORE_REF}' && 'macos-15' || ({selection})"
            assert f"- runner: {github_hosted}\n" in source, relative
        expected_selection = f"runs-on: ${{{{ {selection} }}}}"
        assert sum(line.strip() == expected_selection for line in source.splitlines()) == 1, relative


def test_pull_request_native_gates_remain_enabled() -> None:
    """Keep Core, Worker, Control Center and film-preview PR gates automatic."""

    automatic_workflows = (
        ".github/workflows/windows-control-center-ci.yml",
        ".github/workflows/macos-core-slice-b-ci.yml",
        ".github/workflows/macos-worker-slice-c-ci.yml",
        ".github/workflows/p0-three-shot-developer-preview.yml",
    )
    for relative in automatic_workflows:
        source = (ROOT / relative).read_text(encoding="utf-8")
        assert "pull_request:" in source

    # 桌宠完整 Release 可选且仅手动执行，不应阻塞正常影视 PR。
    optional_pet_release = (ROOT / ".github/workflows/windows-phase2-release.yml").read_text(
        encoding="utf-8"
    )
    assert "workflow_dispatch:" in optional_pet_release
    assert "pull_request:" not in optional_pet_release
