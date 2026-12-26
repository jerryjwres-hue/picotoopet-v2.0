"""One hosted terminal-only evaluation: rebuild first-party Core once, offline.

Reuse the immutable #786 Windows wheel closure and #787 held GUI slot prep.
No resolver, new public dependencies, website/worker/production app, user
installation, real credential, GPU, or actual owner authorization.
"""

from __future__ import annotations

import argparse
import base64
import csv
import hashlib
import importlib.metadata
import io
import json
import os
import re
import runpy
import shutil
import stat
import sys
import tempfile
from email.parser import BytesParser
from pathlib import Path
from zipfile import ZipFile

REF = "refs/heads/validation/windows-core-terminal-proof-eval-20261226-r7"
REPO = "jerryjwres-hue/picotoopet-v2.0"
OLD_HEAD = "b275ef2d019f29ea397774b62525fbb43cfa5218"
OLD_RUN = "51998149480"
OLD_ARTIFACT = 17930724734
ZIP_SHA = "84c88bd61d521f999baf45a1f651a25d9b95ed7a054abbd131103baacd3e5766"
MANIFEST_SHA = "1694582034b503cd6498b0604cda33e470f9f0f903f2c200a8da29117425f5b7"
OLD_LOCK_SHA = "1035830a16c221972aecec17659b7109e74dda002996292595d8c2ad1aea4b23"
OLD_CORE_SHA = "7bb913d836fec0e244dbbcb7a7930917b6499641a4d87a3bf86887018478e4b2"
ARCHIVE_SHA = "346dfbcb95171dd6d1275e6f8cb2e656cc15cb054c399ae54db57bfad4b1a60f"
BUILD_LOCK_SHA = "c3ce1cc3644bab5bfa32e036599097ae1405ee21300d4b8f3fd8d210ad2477e1"
TEST_LOCK_SHA = "f24e0ae9c3775d4188047ee615adb89f18494e6c9af27636e98faee0a66769df"
UV_SHA = "530a83fa2617804777689e3b88f7e5c80ef5f1e437461710f82d00cf4a868064"
CHILD = "tests/integration/windows_core_terminal_proof_child.py"
CHILD_HASHES = {
    "e3242178f175ed8734f8a1dc6a9123281f1cfcd696802e12098ce5313bfd55ab": 12188,
    "483a2f27f946d51ab3c022660cf725a2afce80e84f084d0aa016fecd77820f5a": 12493,
}
NEW_MEMBERS = {
    "picotoopet_core/config/windows_owner_creation.py",
    "picotoopet_core/config/windows_owner_provisioning.py",
    "picotoopet_core/config/windows_owner_registry.py",
    "picotoopet_core/production/private_terminal_app.py",
    "picotoopet_core/production/private_terminal_pair_io.py",
    "picotoopet_core/production/private_terminal_pair_win32.py",
    "picotoopet_core/production/private_terminal_parent_proof.py",
    "picotoopet_core/production/private_terminal_socket_bridge.py",
    "picotoopet_core/production/terminal_disposition_release.py",
    "picotoopet_core/security/windows_console_diagnostic_lease.py",
    "picotoopet_core/security/windows_console_session_capture.py",
    "picotoopet_core/security/windows_held_path_capture.py",
    "picotoopet_core/security/windows_local_console.py",
    "picotoopet_core/security/windows_owner_dpapi.py",
}
CHANGED_MEMBERS = {
    "picotoopet_core/db/database.py",
    "picotoopet_core/security/owner_principal.py",
}
TESTS = [
    "tests/security/test_windows_console_diagnostic_lease.py",
    "tests/security/test_windows_console_session_capture.py",
    "tests/security/test_windows_held_path_capture.py",
    "tests/security/test_windows_local_console_evidence.py",
    "tests/security/test_windows_owner_ancestor_policy.py",
    "tests/security/test_windows_owner_creation.py",
    "tests/security/test_windows_owner_creation_parent.py",
    "tests/security/test_windows_owner_creation_rename.py",
    "tests/security/test_windows_owner_dpapi.py",
    "tests/security/test_windows_owner_dpapi_protect.py",
    "tests/security/test_windows_owner_provisioning.py",
    "tests/security/test_windows_owner_registry.py",
    "tests/production/test_terminal_disposition_release.py",
    "tests/production/test_private_terminal_app.py",
    "tests/production/test_private_terminal_hosted_child_source.py",
    "tests/production/test_private_terminal_loop_pair.py",
    "tests/production/test_private_terminal_pair_io.py",
    "tests/production/test_private_terminal_pair_win32_source.py",
    "tests/production/test_private_terminal_peer_diagnostic.py",
    "tests/production/test_private_terminal_parent_proof.py",
    "tests/production/test_private_terminal_socket_bridge_source.py",
    "tests/unit/security/test_owner_principal_v1.py",
]


def require(ok: bool, reason: str) -> None:
    if not ok:
        raise RuntimeError(reason)


def sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def copy_new(source: Path, target: Path) -> None:
    with source.open("rb") as inp, target.open("xb") as out:
        shutil.copyfileobj(inp, out, 65536)


def stage_auxiliary(archive: Path, work: Path, direct: dict, helper: dict) -> dict:
    # stage_wheels already verified every member of the exact original ZIP;
    # recheck its identity before/after extracting only the two other groups.
    require(direct["digest"](archive) == ZIP_SHA, "ORIGINAL_WHEEL_ARCHIVE_CHANGED")
    out = {}
    with ZipFile(archive) as zipped:
        raw = zipped.read("manifest.json")
        require(sha(raw) == MANIFEST_SHA, "ORIGINAL_MANIFEST_CHANGED")
        m = json.loads(raw, object_pairs_hook=direct["no_duplicates"])
        rows = {r["path"]: r for r in m["files"]}
        for group, count, lock_sha in (
            ("build", 1, BUILD_LOCK_SHA),
            ("acceptance", 6, TEST_LOCK_SHA),
        ):
            records = m["wheels"][group]
            require(
                len(records) == count and len({r["name"] for r in records}) == count,
                "AUXILIARY_EXACT_COUNT",
            )
            wheelhouse = work / (group + "-wheelhouse")
            wheelhouse.mkdir()
            for record in records:
                name = record["file"]
                leaf = f"payload/{group}-wheelhouse/{name}"
                row = rows[leaf]
                info = zipped.getinfo(leaf)
                require(
                    Path(name).name == name
                    and name.endswith(".whl")
                    and record["sha256"] == row["sha256"]
                    and 0 < record["bytes"] == row["bytes"] == info.file_size <= 64 * 1024 * 1024,
                    "EXACT_AUXILIARY_MEMBER",
                )
                count_bytes = 0
                digest = hashlib.sha256()
                with zipped.open(info) as inp, (wheelhouse / name).open("xb") as dst:
                    while chunk := inp.read(65536):
                        count_bytes += len(chunk)
                        require(count_bytes <= info.file_size, "AUXILIARY_MEMBER_LIMIT")
                        digest.update(chunk)
                        dst.write(chunk)
                require(
                    count_bytes == info.file_size and digest.hexdigest() == record["sha256"],
                    "AUXILIARY_MEMBER_HASH",
                )
            lock = work / (group + ".lock")
            content = zipped.read(group + ".lock")
            require(sha(content) == lock_sha, "AUXILIARY_LOCK_HASH")
            with lock.open("xb") as handle:
                handle.write(content)
            require(helper["wheel_set"](wheelhouse) == records, "AUXILIARY_WHEEL_METADATA")
            helper["require_lock"](lock, records)
            out[group] = (wheelhouse, lock, records)
    require(direct["digest"](archive) == ZIP_SHA, "ORIGINAL_ARCHIVE_CLOSURE")
    require(
        out["build"][2][0]["name"] == "uv-build"
        and out["build"][2][0]["version"] == "0.11.33"
        and out["build"][2][0]["sha256"] == UV_SHA,
        "EXACT_UV_BUILD_WHEEL",
    )
    return out


def metadata(z: ZipFile):
    names = [n for n in z.namelist() if n.endswith(".dist-info/METADATA")]
    require(len(names) == 1 and z.getinfo(names[0]).file_size <= 1024 * 1024, "PROJECT_METADATA")
    return BytesParser().parsebytes(z.read(names[0]))


def verify_record(z: ZipFile, record: str) -> None:
    data = z.read(record)
    require(len(data) <= 1024 * 1024, "PROJECT_RECORD_LIMIT")
    rows = list(csv.reader(io.StringIO(data.decode("utf-8"))))
    files = {member.filename for member in z.infolist() if not member.is_dir()}
    require(
        all(len(row) == 3 for row in rows)
        and len(rows) == len(files)
        and {row[0] for row in rows} == files,
        "PROJECT_RECORD_MEMBERSHIP",
    )
    for name, digest, size in rows:
        if name == record:
            require(digest == size == "", "PROJECT_RECORD_SELF")
            continue
        raw = z.read(name)
        actual = "sha256=" + base64.urlsafe_b64encode(hashlib.sha256(raw).digest()).decode(
            "ascii"
        ).rstrip("=")
        require(size == str(len(raw)) and digest == actual, "PROJECT_RECORD_HASH")


def verify_project_delta(old: Path, new: Path, repo: Path) -> list[dict]:
    """Exact old member closure plus only reviewed additions and source edits.

    Wheel ZIP directory entries already exist for all changed package folders.
    No old third-party wheel is rebuilt; RECORD is the sole generated member
    allowed to change besides the exact reviewed module bytes.
    """
    with ZipFile(old) as a, ZipFile(new) as b:
        before, after = set(a.namelist()), set(b.namelist())
        require(
            len(before) == len(a.namelist())
            and len(after) == len(b.namelist())
            and not (NEW_MEMBERS & before)
            and before >= CHANGED_MEMBERS
            and after == before | NEW_MEMBERS,
            "FIRST_PARTY_WHEEL_MEMBERSHIP",
        )
        left, right = metadata(a), metadata(b)
        for header in ("Name", "Version", "Requires-Python", "Requires-Dist", "Provides-Extra"):
            require(
                left.get_all(header, []) == right.get_all(header, []),
                "FIRST_PARTY_DEPENDENCY_DELTA",
            )
        record = [n for n in before if n.endswith(".dist-info/RECORD")]
        require(len(record) == 1, "FIRST_PARTY_RECORD")
        verify_record(a, record[0])
        verify_record(b, record[0])
        changed = NEW_MEMBERS | CHANGED_MEMBERS
        for name in before - changed - set(record):
            ai, bi = a.getinfo(name), b.getinfo(name)
            require(
                ai.file_size == bi.file_size <= 64 * 1024 * 1024, "UNCHANGED_PROJECT_MEMBER_SIZE"
            )
            require(a.read(name) == b.read(name), "UNCHANGED_PROJECT_MEMBER_HASH")
        result = []
        for name in sorted(changed):
            actual = b.read(name)
            source = repo / "src" / name
            require(
                stat.S_ISREG(source.lstat().st_mode)
                and not (source.lstat().st_file_attributes & 0x400)
                and source.stat().st_nlink == 1
                and source.read_bytes() == actual,
                "EXACT_REVIEWED_PROJECT_MEMBER",
            )
            if name == "picotoopet_core/production/private_terminal_pair_win32.py":
                require(
                    {
                        "dd8425c1507bb83cb88e9400e22cc23bbb4599fc31232ef012ccef7adbada74b": 12972,
                        "afbfd6e68fd3b48b743e1ba4d5b9332a27c25e1b84d83da679eb84c5820206ed": 13333,
                    }.get(sha(actual)) == len(actual),
                    "EXACT_REMOTE_REJECT_PROJECT_MEMBER",
                )
            if name == "picotoopet_core/production/private_terminal_socket_bridge.py":
                require(
                    {
                        "c5c961b7e3c987bbe7127d22cfbeb4704d6c6060337f5a46365fadce0ca2365b": 27283,
                        "afbf9d91d15b115d2497b741b62e74fe4ba1ae55ac434ad06ab9dce2fff45354": 28023,
                    }.get(sha(actual)) == len(actual),
                    "EXACT_PEER_DIAGNOSTIC_PROJECT_MEMBER",
                )
            if name == "picotoopet_core/production/private_terminal_pair_io.py":
                require(
                    {
                        "6d35627fb2f4ea49f9ebf6950654552afe734a7fd4319f1c70b3ad66f6eee67a": 13624,
                        "996598f3cff5d5b75bb992b1a4bcc3f22f0999df89a41f98471b0f8dd727d289": 14020,
                    }.get(sha(actual)) == len(actual),
                    "EXACT_LOOP_PAIR_PROJECT_MEMBER",
                )
            if name == "picotoopet_core/production/private_terminal_parent_proof.py":
                require(
                    {
                        "507d3563d0e5d9894e46a8a8bdc3ba431996d034e33c7f78c8cbf2f54cf9c7ef": 15711,
                        "d82c652c544a0c9980cfdd0a8f7302395f2697619bee125ff9a9d90a9cada6cf": 16162,
                    }.get(sha(actual)) == len(actual),
                    "EXACT_LOOP_CURRENT_PROJECT_MEMBER",
                )
            result.append(
                {
                    "path": name,
                    "bytes": len(actual),
                    "sha256": sha(actual),
                    "change": "added" if name in NEW_MEMBERS else "modified",
                }
            )
        return result


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repo", type=Path, required=True)
    parser.add_argument("--artifact", type=Path, required=True)
    parser.add_argument("--python-root", type=Path, required=True)
    args = parser.parse_args()
    require(
        os.environ.get("GITHUB_ACTIONS") == "true"
        and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
        and os.environ.get("RUNNER_OS") == "Windows"
        and os.environ.get("RUNNER_ARCH") == "X64"
        and os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
        and os.environ.get("GITHUB_REF") == REF
        and os.environ.get("GITHUB_SHA") == os.environ.get("GITHUB_WORKFLOW_SHA")
        and os.environ.get("GITHUB_RUN_ATTEMPT") == "1"
        and os.environ.get("GITHUB_REPOSITORY") == REPO
        and sys.version_info[:3] == (3, 12, 13),
        "TERMINAL_HOSTED_ONLY",
    )
    runner = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    repo = args.repo.resolve(strict=True)
    require(repo == Path(os.environ["GITHUB_WORKSPACE"]).resolve(strict=True), "EXACT_REPO")
    python_root = args.python_root.resolve(strict=True)
    slot = python_root / "python"
    archive = python_root / "cpython-3.12.13+20260510-x86_64-pc-windows-msvc-install_only.tar.gz"
    direct = runpy.run_path(str(repo / "scripts/windows/core/prepare_direct_gui_evaluation.py"))
    helper = runpy.run_path(str(repo / "scripts/windows/core/build_offline_evaluation.py"))
    require(
        python_root.is_relative_to(runner)
        and args.artifact.resolve(strict=True).is_relative_to(runner)
        and direct["digest"](archive) == ARCHIVE_SHA
        and archive.stat().st_size == 45962574
        and Path(sys.executable).resolve(strict=True) == slot / "python.exe"
        and not (slot / "pyvenv.cfg").exists(),
        "EXACT_STANDALONE",
    )
    base_snapshot = direct["snapshot"](slot)
    work = Path(tempfile.mkdtemp(prefix="windows-terminal-proof-", dir=runner))
    original, original_lock, original_records = direct["stage_wheels"](args.artifact, work)
    require(helper["wheel_set"](original) == original_records, "ORIGINAL_RUNTIME_WHEELS")
    helper["require_lock"](original_lock, original_records)
    extras = stage_auxiliary(args.artifact, work, direct, helper)
    old_project = next(r for r in original_records if r["name"] == "picotoopet-core")
    require(
        old_project["sha256"] == OLD_CORE_SHA
        and old_project["version"] == "2.3.0.dev2"
        and len(original_records) == 62,
        "EXACT_PRIOR_FIRST_PARTY",
    )
    builder = helper["venv"](work / "builder", work)
    require(
        helper["installed_versions"](builder, cwd=work) == {"pip": "25.0.1"}, "BUILDER_BOOTSTRAP"
    )
    build_wheels, build_lock, build_records = extras["build"]
    helper["offline_install"](builder, build_wheels, build_lock, cwd=work)
    helper["verify_installed"](builder, {"pip": "25.0.1", "uv-build": "0.11.33"}, cwd=work)
    dist = work / "new-project-dist"
    dist.mkdir()
    helper["build_project_wheel"](builder, build_records[0], build_wheels, repo, dist, cwd=work)
    new_records = helper["wheel_set"](dist)
    require(
        len(new_records) == 1
        and new_records[0]["name"] == "picotoopet-core"
        and new_records[0]["version"] == old_project["version"]
        and new_records[0]["sha256"] != OLD_CORE_SHA,
        "EXACT_ONE_NEW_CORE_WHEEL",
    )
    new_project = new_records[0]
    new_wheel = dist / new_project["file"]
    member_delta = verify_project_delta(original / old_project["file"], new_wheel, repo)
    require(len(member_delta) == 16, "EXACT_PROJECT_DELTA")
    print(
        "WINDOWS_CORE_TERMINAL_FIRST_PARTY=PASS; ONE_OFFLINE_WHEEL; "
        "EXACT_16_MEMBER_DELTA; DEPENDENCIES_UNCHANGED"
    )

    runtime = work / "terminal-runtime-wheelhouse"
    runtime.mkdir()
    for row in original_records:
        source = new_wheel if row == old_project else original / row["file"]
        copy_new(source, runtime / source.name)
    records = helper["wheel_set"](runtime)
    require(
        records
        == sorted(
            [new_project if r == old_project else r for r in original_records],
            key=lambda r: r["name"],
        )
        and len(records) == 62,
        "EXACT_RUNTIME_REPLACEMENT",
    )
    lock = work / "terminal-runtime.lock"
    helper["write_lock"](lock, records)
    helper["require_lock"](lock, records)
    expected = helper["versions"](records)

    # Separate offline acceptance venv, exactly old six test wheels and the
    # new runtime closure. Overlapping records must be byte-identical.
    acceptance_wheels, acceptance_lock, acceptance_records = extras["acceptance"]
    helper["require_lock"](acceptance_lock, acceptance_records)
    acceptance_union = work / "terminal-acceptance-wheelhouse"
    acceptance_union.mkdir()
    combined = {r["name"]: r for r in records}
    for row in records:
        copy_new(runtime / row["file"], acceptance_union / row["file"])
    for row in acceptance_records:
        if row["name"] in combined:
            require(combined[row["name"]] == row, "EXACT_ACCEPTANCE_OVERLAP")
        else:
            combined[row["name"]] = row
            copy_new(acceptance_wheels / row["file"], acceptance_union / row["file"])
    combined_records = helper["wheel_set"](acceptance_union)
    require(
        combined_records == sorted(combined.values(), key=lambda r: r["name"])
        and len(combined_records) == 66,
        "EXACT_ACCEPTANCE_REPLACEMENT",
    )
    combined_lock = work / "terminal-acceptance.lock"
    helper["write_lock"](combined_lock, combined_records)
    tests_python = helper["venv"](work / "tests", work)
    require(
        helper["installed_versions"](tests_python, cwd=work) == {"pip": "25.0.1"}, "TEST_BOOTSTRAP"
    )
    helper["offline_install"](tests_python, acceptance_union, combined_lock, cwd=work)
    helper["verify_installed"](
        tests_python, {"pip": "25.0.1", **helper["versions"](combined_records)}, cwd=work
    )
    require(all((repo / test).is_file() for test in TESTS), "EXACT_SELECTED_TESTS")
    # Two existing POSIX-only Keychain filesystem mode tests remain excluded
    # explicitly; this Windows run does not claim Mac acceptance.
    test_code = (
        "from pathlib import Path;import sys,pytest,picotoopet_core;"
        "assert Path(picotoopet_core.__file__).resolve()"
        ".is_relative_to(Path(sys.prefix).resolve());"
        "raise SystemExit(pytest.main(sys.argv[1:]))"
    )
    helper["run"](
        [
            str(tests_python),
            "-I",
            "-B",
            "-c",
            test_code,
            "-q",
            "--tb=short",
            "-p",
            "no:cacheprovider",
            "--import-mode=prepend",
            "-k",
            "not test_protected_registry_needs_file_permissions_and_matching_keychain "
            "and not test_registry_rejects_wrong_secret_and_bad_json",
            *[str(repo / test) for test in TESTS],
        ],
        cwd=work,
        timeout=300,
    )
    print(
        "WINDOWS_CORE_TERMINAL_PYTHON_TESTS=PASS; EXACT_OFFLINE_NEW_WHEEL; "
        "TWO_POSIX_ONLY_EXCLUSIONS"
    )

    # Separate installer-only venv; no site or package mutation to the actual
    # standalone interpreter except one exact fresh core-site directory.
    installer = helper["venv"](work / "installer", work)
    bootstrap = helper["installed_versions"](installer, cwd=work)
    require(bootstrap == {"pip": "25.0.1"}, "INSTALLER_BOOTSTRAP")
    site = slot / "core-site"
    require(not site.exists(), "FRESH_TERMINAL_CORE_SITE")
    helper["pip"](
        installer,
        [
            "install",
            "--no-index",
            "--no-deps",
            "--no-cache-dir",
            "--no-compile",
            "--find-links",
            str(runtime),
            "--only-binary=:all:",
            "--require-hashes",
            "--target",
            str(site),
            "-r",
            str(lock),
        ],
        cwd=work,
    )
    observed = {}
    for item in importlib.metadata.distributions(path=[str(site)]):
        name = re.sub(r"[-_.]+", "-", item.metadata["Name"]).lower()
        require(name not in observed, "TERMINAL_TARGET_DUPLICATE")
        observed[name] = item.version
    require(observed == expected, "TERMINAL_EXACT_TARGET_METADATA")
    check = (
        "import runpy,sys;sys.path.insert(0,sys.argv[1]);"
        "sys.argv=['pip','check'];runpy.run_module('pip',run_name='__main__')"
    )
    helper["run"]([str(installer), "-I", "-B", "-c", check, str(site)], cwd=work, timeout=90)
    direct["require_directory"](site)
    require(
        {p.name for p in site.glob("*.pth")} == {"pywin32.pth"}
        and direct["digest"](site / "pywin32.pth") == direct["PTH_SHA"]
        and direct["digest"](site / "win32/lib/pywin32_bootstrap.py") == direct["BOOTSTRAP_SHA"]
        and not (site / "sitecustomize.py").exists()
        and not (site / "usercustomize.py").exists(),
        "TERMINAL_EXACT_SITE_HOOKS",
    )
    final_snapshot = direct["snapshot"](slot)
    require(
        [
            row
            for row in final_snapshot
            if row["path"] != "core-site" and not row["path"].startswith("core-site/")
        ]
        == base_snapshot,
        "TERMINAL_STANDALONE_BASE_CHANGED",
    )
    child = repo / CHILD
    child_sha = direct["digest"](child)
    require(
        child_sha in CHILD_HASHES and child.stat().st_size == CHILD_HASHES[child_sha],
        "TERMINAL_EXACT_CHILD_SOURCE",
    )
    profile = {
        "schema": "windows_core_terminal_proof_fixture.v1",
        "source_head": os.environ["GITHUB_SHA"],
        "source_ref": REF,
        "artifact_sha256": ZIP_SHA,
        "artifact_run": OLD_RUN,
        "runtime_manifest_sha256": MANIFEST_SHA,
        "runtime_lock_sha256": direct["digest"](lock),
        "core_wheel_sha256": new_project["sha256"],
        "python_archive_sha256": ARCHIVE_SHA,
        "slot": str(slot),
        "pythonw_sha256": direct["digest"](slot / "pythonw.exe"),
        "site_target": str(site),
        "installer_bootstrap": bootstrap,
        "runtime_versions": observed,
        "github_run_id": os.environ["GITHUB_RUN_ID"],
        "child": str(child),
        "child_sha256": child_sha,
        "runtime_root": str(work / "terminal-runtime"),
        "port": 8765,
        "files": final_snapshot,
    }
    profile_path = work / "terminal-profile.json"
    with profile_path.open("x", encoding="ascii", newline="\n") as handle:
        json.dump(profile, handle, sort_keys=True, separators=(",", ":"), ensure_ascii=True)
    profile_sha = direct["digest"](profile_path)

    # Closed evaluation-only evidence: one newly built first-party wheel and
    # locks; all other wheels are referenced by exact #786 manifest records.
    # Never upload profile paths, fixture ledger, owner token, or raw output.
    evidence = work / "terminal-evaluation-evidence"
    evidence.mkdir()
    for src, name in [
        (new_wheel, new_wheel.name),
        (lock, "runtime.lock"),
        (build_lock, "build.lock"),
        (acceptance_lock, "acceptance.lock"),
        (combined_lock, "acceptance-union.lock"),
    ]:
        copy_new(src, evidence / name)
    (evidence / "SCOPE.txt").write_text(
        "Windows terminal-only hosted CPU evaluation; no user installation, "
        "no production authority, no real owner setup.\n",
        encoding="ascii",
        newline="\n",
    )
    files = [
        {"path": f.name, "bytes": f.stat().st_size, "sha256": direct["digest"](f)}
        for f in sorted(evidence.iterdir())
    ]
    manifest = {
        "schema": "windows_core_terminal_evaluation_manifest.v1",
        "source_head": os.environ["GITHUB_SHA"],
        "source_ref": REF,
        "github_repository": REPO,
        "github_run_id": os.environ["GITHUB_RUN_ID"],
        "github_run_attempt": 1,
        "github_workflow_ref": os.environ["GITHUB_WORKFLOW_REF"],
        "prior_artifact_id": OLD_ARTIFACT,
        "prior_run_id": OLD_RUN,
        "prior_source_head": OLD_HEAD,
        "prior_zip_sha256": ZIP_SHA,
        "prior_manifest_sha256": MANIFEST_SHA,
        "prior_runtime_lock_sha256": OLD_LOCK_SHA,
        "python_archive_sha256": ARCHIVE_SHA,
        "python_version": "3.12.13",
        "platform": "win_amd64",
        "bootstrap_pip": bootstrap["pip"],
        "old_core_sha256": OLD_CORE_SHA,
        "new_core": new_project,
        "member_delta": member_delta,
        "wheel_records": {
            "runtime": records,
            "build": build_records,
            "acceptance": acceptance_records,
            "acceptance_union": combined_records,
        },
        "child_sha256": child_sha,
        "profile_sha256": profile_sha,
        "user_install_allowed": False,
        "production_authority": False,
        "actual_owner_provisioning": False,
        "runtime_readiness_verified": False,
        "files": files,
    }
    with (evidence / "manifest.json").open("x", encoding="ascii", newline="\n") as handle:
        json.dump(manifest, handle, sort_keys=True, separators=(",", ":"), ensure_ascii=True)
    require(
        {p.name for p in evidence.iterdir()} == {r["path"] for r in files} | {"manifest.json"},
        "TERMINAL_EVIDENCE_MEMBERSHIP",
    )
    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8", newline="\n") as handle:
        handle.write(f"profile={profile_path}\nprofile_sha256={profile_sha}\n")
        handle.write(f"evidence_root={evidence}\n")
        handle.write(f"evidence_manifest_sha256={direct['digest'](evidence / 'manifest.json')}\n")
    print(
        "WINDOWS_CORE_TERMINAL_OFFLINE_SLOT=PASS; EXACT_62_RUNTIME_WHEELS; "
        "PRIVATE_STANDALONE; NO_RESOLVER"
    )


if __name__ == "__main__":
    main()
