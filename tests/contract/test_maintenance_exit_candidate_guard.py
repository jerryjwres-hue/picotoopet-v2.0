"""Pure hosted-candidate guard tests. No process launch, OS/environment mutation or installer."""
from __future__ import annotations

import importlib.util
import unittest
from pathlib import Path

MODULE_PATH = Path(__file__).resolve().parents[2] / "scripts/ci/test_published_maintenance_exit.py"
SPEC = importlib.util.spec_from_file_location("maintenance_exit_candidate", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)

REPO = "jerryjwres-hue/picotoopet-v2.0"
PR_BRANCH = "fix/p0-delivery-replay-verify-readiness-20261217"
CANDIDATE = "validation/r4-ui-preview-candidate-20261224"
REF = "refs/heads/" + CANDIDATE
WORKFLOW_REF = REPO + "/.github/workflows/windows-ui-preview-release.yml@" + REF
SHA = "a" * 40
OTHER_SHA = "b" * 40


def common() -> dict[str, str]:
    return {
        "GITHUB_ACTIONS": "true",
        "RUNNER_ENVIRONMENT": "github-hosted",
        "RUNNER_OS": "Windows",
        "GITHUB_REPOSITORY": REPO,
        "PICOTOO_SOURCE_HEAD_SHA": SHA,
    }


def current() -> dict[str, str]:
    return common() | {
        "GITHUB_EVENT_NAME": "workflow_dispatch",
        "GITHUB_HEAD_REF": "",
        "GITHUB_REF": REF,
        "GITHUB_REF_NAME": CANDIDATE,
        "GITHUB_WORKFLOW_REF": WORKFLOW_REF,
        "GITHUB_WORKFLOW_SHA": SHA,
        "GITHUB_SHA": SHA,
        "PICOTOO_SOURCE_REF": CANDIDATE,
    }


def ref_event(ref: str = CANDIDATE) -> dict:
    return {"ref": ref, "repository": {"full_name": REPO}}


def legacy() -> dict[str, str]:
    return common() | {
        "GITHUB_EVENT_NAME": "pull_request",
        "GITHUB_HEAD_REF": PR_BRANCH,
    }


def pr_event() -> dict:
    return {"number": 371, "pull_request": {"head": {"repo": {"full_name": REPO}, "sha": SHA}}}


def check(platform: str, env: dict[str, str], event: dict, head: str | None) -> None:
    # Never patch os.environ, sys.platform, event files, or invoke the real hosted wrapper.
    context = getattr(MODULE, "require_hosted_context", None)
    validate = getattr(MODULE, "require_hosted_event", None)
    assert callable(context) and callable(validate), "CANDIDATE_GUARD_RED: isolated guard interface missing"
    context(platform, env)
    validate(env, event, head)


class TestMaintenanceExitCandidateGuard(unittest.TestCase):
    def test_exact_manual_candidate(self) -> None:
        check("win32", current(), ref_event(), SHA)
        check("win32", current(), ref_event(REF), SHA)

    def test_exact_new_offline_editorial_candidate(self) -> None:
        branch = "validation/r5-offline-editorial-ui-preview-20261224"
        ref = "refs/heads/" + branch
        workflow = REPO + "/.github/workflows/windows-ui-preview-release.yml@" + ref
        env = current() | {
            "GITHUB_REF": ref, "GITHUB_REF_NAME": branch,
            "GITHUB_WORKFLOW_REF": workflow, "PICOTOO_SOURCE_REF": branch,
        }
        check("win32", env, ref_event(branch), SHA)
        check("win32", env, ref_event(ref), SHA)
        for key, value in (
            ("GITHUB_REF", REF), ("GITHUB_REF_NAME", CANDIDATE),
            ("GITHUB_WORKFLOW_REF", WORKFLOW_REF), ("PICOTOO_SOURCE_REF", CANDIDATE),
            ("RUNNER_ENVIRONMENT", "self-hosted"),
        ):
            with self.subTest(key=key), self.assertRaisesRegex(RuntimeError, "DISPOSABLE_ACTIONS_ONLY"):
                check("win32", env | {key: value}, ref_event(branch), SHA)
        for bad_event, bad_env in (
            (ref_event(), env),
            (ref_event(branch), env | {"GITHUB_WORKFLOW_SHA": OTHER_SHA}),
            (ref_event(branch), env | {"PICOTOO_SOURCE_HEAD_SHA": OTHER_SHA}),
        ):
            with self.assertRaisesRegex(RuntimeError, "ISOLATED_CANDIDATE_ONLY"):
                check("win32", bad_env, bad_event, SHA)

    def test_exact_player_candidate_does_not_impersonate_r5_or_pr(self) -> None:
        player = "validation/r7-offline-editorial-player-20261224"
        ref = "refs/heads/" + player
        env = current() | {
            "GITHUB_REF": ref, "GITHUB_REF_NAME": player, "PICOTOO_SOURCE_REF": player,
            "GITHUB_WORKFLOW_REF": REPO + "/.github/workflows/windows-ui-preview-release.yml@" + ref,
        }
        check("win32", env, ref_event(player), SHA)
        for key, wrong in (
            ("GITHUB_HEAD_REF", PR_BRANCH), ("PICOTOO_SOURCE_REF", CANDIDATE),
            ("GITHUB_WORKFLOW_REF", WORKFLOW_REF), ("RUNNER_ENVIRONMENT", "self-hosted"),
        ):
            with self.assertRaises(RuntimeError):
                check("win32", env | {key: wrong}, ref_event(player), SHA)
        for event, head in ((pr_event(), SHA), (ref_event(CANDIDATE), SHA), (ref_event(player), OTHER_SHA)):
            with self.assertRaises(RuntimeError):
                check("win32", env, event, head)

    def test_wrong_runner_event_and_branch(self) -> None:
        with self.assertRaisesRegex(RuntimeError, "DISPOSABLE_ACTIONS_ONLY"):
            check("linux", current(), ref_event(), SHA)
        for key, value in (
            ("GITHUB_ACTIONS", "false"),
            ("RUNNER_ENVIRONMENT", "self-hosted"),
            ("RUNNER_OS", "Linux"),
            ("GITHUB_REPOSITORY", "other/project"),
            ("GITHUB_EVENT_NAME", "push"),
            ("GITHUB_HEAD_REF", PR_BRANCH),
            ("GITHUB_REF", "refs/tags/" + CANDIDATE),
            ("GITHUB_REF", REF + "-other"),
            ("GITHUB_REF_NAME", CANDIDATE + "-other"),
            ("GITHUB_WORKFLOW_REF", REPO + "/.github/workflows/other.yml@" + REF),
            ("PICOTOO_SOURCE_REF", PR_BRANCH),
        ):
            with self.subTest(key=key, value=value), self.assertRaisesRegex(RuntimeError, "DISPOSABLE_ACTIONS_ONLY"):
                check("win32", current() | {key: value}, ref_event(), SHA)

    def test_event_and_sha_mismatch(self) -> None:
        for event in (
            ref_event(CANDIDATE + "-other"),
            ref_event("refs/tags/" + CANDIDATE),
            {"ref": CANDIDATE, "repository": {"full_name": "other/project"}},
            {"ref": CANDIDATE},
            pr_event(),
            ref_event() | {"pull_request": pr_event()["pull_request"]},
            {},
        ):
            with self.subTest(event=event), self.assertRaisesRegex(RuntimeError, "ISOLATED_CANDIDATE_ONLY"):
                check("win32", current(), event, SHA)
        for env, actual in (
            (current() | {"GITHUB_SHA": OTHER_SHA}, SHA),
            (current() | {"PICOTOO_SOURCE_HEAD_SHA": OTHER_SHA}, SHA),
            (current() | {"GITHUB_WORKFLOW_SHA": OTHER_SHA}, SHA),
            ({k: v for k, v in current().items() if k != "GITHUB_WORKFLOW_SHA"}, SHA),
            (current() | {"GITHUB_SHA": "abc", "PICOTOO_SOURCE_HEAD_SHA": "abc"}, "abc"),
            (current(), OTHER_SHA),
            (current(), None),
        ):
            with self.subTest(env=env, actual=actual), self.assertRaisesRegex(RuntimeError, "ISOLATED_CANDIDATE_ONLY"):
                check("win32", env, ref_event(), actual)

    def test_original_pr371_unchanged(self) -> None:
        # Original PR371 retains its own real event evidence; no manual candidate fallback.
        check("win32", legacy(), pr_event(), None)
        for env in (
            legacy() | {"GITHUB_HEAD_REF": CANDIDATE},
            legacy() | {"GITHUB_REPOSITORY": "other/project"},
            legacy() | {"RUNNER_ENVIRONMENT": "self-hosted"},
        ):
            with self.subTest(env=env), self.assertRaisesRegex(RuntimeError, "DISPOSABLE_ACTIONS_ONLY"):
                check("win32", env, pr_event(), None)
        for event in (
            pr_event() | {"number": 372},
            {"number": 371, "pull_request": {"head": {"repo": {"full_name": "other/project"}, "sha": SHA}}},
            {"number": 371, "pull_request": {"head": {"repo": {"full_name": REPO}, "sha": OTHER_SHA}}},
        ):
            with self.subTest(event=event), self.assertRaisesRegex(RuntimeError, "ISOLATED_CANDIDATE_ONLY"):
                check("win32", legacy(), event, None)


if __name__ == "__main__":
    unittest.main()
