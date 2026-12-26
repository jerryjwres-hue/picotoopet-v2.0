"""Hosted-only direct GUI Core staging: consume exact #786, no resolver."""
from __future__ import annotations

import argparse
import hashlib
import importlib.metadata
import json
import os
import re
import runpy
import stat
import sys
import tempfile
from pathlib import Path
from zipfile import ZipFile

REF = "refs/heads/validation/windows-core-direct-gui-eval-20261226"
SOURCE = "b275ef2d019f29ea397774b62525fbb43cfa5218"
ARCHIVE_SHA = "346dfbcb95171dd6d1275e6f8cb2e656cc15cb054c399ae54db57bfad4b1a60f"
ZIP_SHA = "84c88bd61d521f999baf45a1f651a25d9b95ed7a054abbd131103baacd3e5766"
MANIFEST_SHA = "1694582034b503cd6498b0604cda33e470f9f0f903f2c200a8da29117425f5b7"
LOCK_SHA = "1035830a16c221972aecec17659b7109e74dda002996292595d8c2ad1aea4b23"
CORE_WHEEL_SHA = "7bb913d836fec0e244dbbcb7a7930917b6499641a4d87a3bf86887018478e4b2"
PTH_SHA = "e7cd73df98b91c407dfd96d1f4dd18b7f9a60f29902b92cf5ece79b6eb637b81"
BOOTSTRAP_SHA = "fd31f27bc85a6b9c974670838b6eefafb32991be4a9f840f96a4f5524df3b3c3"


def require(value: bool, reason: str) -> None:
    if not value:
        raise RuntimeError(reason)


def digest(path: Path) -> str:
    info = path.lstat()
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1
            and not getattr(info, "st_file_attributes", 0) & 0x400, "NONORDINARY_FILE")
    with path.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest()


def no_duplicates(rows: list[tuple]) -> dict:
    result: dict = {}
    for key, value in rows:
        require(key not in result, "DUPLICATE_MANIFEST_KEY")
        result[key] = value
    return result


def require_directory(path: Path) -> None:
    info = path.lstat()
    require(stat.S_ISDIR(info.st_mode) and not getattr(info, "st_file_attributes", 0) & 0x400,
            "NONORDINARY_DIRECTORY")


def snapshot(slot: Path) -> list[dict]:
    """Bounded exact ordinary tree, no link/case aliases; sampling not a sandbox."""
    require_directory(slot)
    rows = []
    count = 0
    total = 0
    seen: set[str] = set()
    for base, directories, files in os.walk(slot, followlinks=False):
        for name in sorted(directories + files):
            child = Path(base) / name
            relative = child.relative_to(slot).as_posix()
            count += 1
            require(count <= 50000 and relative.casefold() not in seen, "SLOT_MEMBER_LIMIT")
            seen.add(relative.casefold())
            if name in directories:
                require_directory(child)
                rows.append({"path": relative, "kind": "directory"})
                continue
            size = child.lstat().st_size
            total += size
            require(size <= 256 * 1024 * 1024 and total <= 1024 * 1024 * 1024,
                    "SLOT_BYTES_LIMIT")
            rows.append({"path": relative, "kind": "file", "bytes": size, "sha256": digest(child)})
    return sorted(rows, key=lambda row: row["path"])


def stage_wheels(archive: Path, work: Path) -> tuple[Path, Path, list[dict]]:
    require(archive.stat().st_size == 28394944 and digest(archive) == ZIP_SHA, "OFFICIAL_ZIP_SHA")
    wheels = work / "runtime-wheelhouse"
    wheels.mkdir()
    lock = work / "runtime.lock"
    with ZipFile(archive) as zipped:
        entries = zipped.infolist()
        require(len(entries) == 75 and len({x.filename.casefold() for x in entries}) == 75,
                "OFFICIAL_ZIP_MEMBERS")
        for entry in entries:
            require(not entry.is_dir() and not stat.S_ISLNK(entry.external_attr >> 16)
                    and not entry.external_attr & 0x400 and not entry.flag_bits & 1
                    and not any(c in entry.filename for c in ("\\", ":", "\0"))
                    and all(p and p not in (".", "..") and not p.endswith((".", " "))
                            for p in entry.filename.split("/")), "OFFICIAL_MEMBER_UNSAFE")
        require(zipped.getinfo("manifest.json").file_size == 32442, "OFFICIAL_MANIFEST_SIZE")
        raw = zipped.read("manifest.json")
        require(hashlib.sha256(raw).hexdigest() == MANIFEST_SHA, "OFFICIAL_MANIFEST_SHA")
        manifest = json.loads(raw, object_pairs_hook=no_duplicates)
        require(manifest["source_head"] == SOURCE and manifest["github_run_id"] == "51998149480"
                and manifest["github_run_attempt"] == 1
                and manifest["github_repository"] == "jerryjwres-hue/picotoopet-v2.0"
                and manifest["python_archive_sha256"] == ARCHIVE_SHA
                and manifest["python_version"] == "3.12.13"
                and manifest["platform"] == "win_amd64"
                and manifest["user_install_allowed"] is False
                and manifest["production_authority"] is False, "OFFICIAL_MANIFEST_BINDING")
        rows = {r["path"]: r for r in manifest["files"]}
        require(len(rows) == len(manifest["files"]) == 74
                and set(rows) | {"manifest.json"} == set(zipped.namelist()), "OFFICIAL_CLOSURE")
        records = manifest["wheels"]["runtime"]
        require(len(records) == 62 and len({r["name"] for r in records}) == 62,
                "OFFICIAL_RUNTIME_WHEEL_COUNT")
        runtime_by_path = {f'payload/runtime-wheelhouse/{r["file"]}': r for r in records}
        require(len(runtime_by_path) == 62, "RUNTIME_WHEEL_DUPLICATE")
        for path, row in rows.items():
            info = zipped.getinfo(path)
            require(0 <= info.file_size == row["bytes"] <= 64 * 1024 * 1024,
                    "OFFICIAL_MEMBER_BYTES")
            hasher = hashlib.sha256()
            data_count = 0
            target = None
            if path in runtime_by_path:
                record = runtime_by_path[path]
                require(record["sha256"] == row["sha256"] and record["bytes"] == row["bytes"],
                        "RUNTIME_WHEEL_RECORD")
                require(Path(record["file"]).name == record["file"]
                        and record["file"].endswith(".whl"), "RUNTIME_WHEEL_NAME")
                target = (wheels / record["file"]).open("xb")
            try:
                with zipped.open(info) as source:
                    while chunk := source.read(65536):
                        data_count += len(chunk)
                        require(data_count <= info.file_size, "MEMBER_EXPANSION")
                        hasher.update(chunk)
                        if target is not None:
                            target.write(chunk)
            finally:
                if target is not None:
                    target.close()
            require(data_count == row["bytes"] and hasher.hexdigest() == row["sha256"],
                    "OFFICIAL_MEMBER_HASH")
        lock_bytes = zipped.read("runtime.lock")
        require(hashlib.sha256(lock_bytes).hexdigest() == LOCK_SHA, "OFFICIAL_LOCK")
        expected = "".join(
            f'{r["name"]}=={r["version"]} --hash=sha256:{r["sha256"]}\n' for r in records
        ).encode()
        require(lock_bytes == expected, "OFFICIAL_LOCK_CLOSURE")
        with lock.open("xb") as handle:
            handle.write(lock_bytes)
    return wheels, lock, records


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repo", type=Path, required=True)
    parser.add_argument("--artifact", type=Path, required=True)
    parser.add_argument("--python-root", type=Path, required=True)
    args = parser.parse_args()
    require(os.environ.get("GITHUB_ACTIONS") == "true"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
            and os.environ.get("RUNNER_OS") == "Windows"
            and os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
            and os.environ.get("GITHUB_REF") == REF
            and os.environ.get("GITHUB_SHA") == os.environ.get("GITHUB_WORKFLOW_SHA")
            and os.environ.get("GITHUB_RUN_ATTEMPT") == "1"
            and os.environ.get("GITHUB_REPOSITORY") == "jerryjwres-hue/picotoopet-v2.0"
            and sys.version_info[:3] == (3, 12, 13), "HOSTED_DIRECT_GUI_ONLY")
    runner = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    repo = args.repo.resolve(strict=True)
    require(repo == Path(os.environ["GITHUB_WORKSPACE"]).resolve(strict=True), "REPO")
    python_root = args.python_root.resolve(strict=True)
    slot = python_root / "python"
    archive = python_root / "cpython-3.12.13+20260510-x86_64-pc-windows-msvc-install_only.tar.gz"
    require(python_root.is_relative_to(runner)
            and args.artifact.resolve(strict=True).is_relative_to(runner)
            and digest(archive) == ARCHIVE_SHA and archive.stat().st_size == 45962574
            and Path(sys.executable).resolve(strict=True) == slot / "python.exe"
            and not (slot / "pyvenv.cfg").exists(), "STANDALONE_INTERPRETER_PIN")
    base_snapshot = snapshot(slot)
    helper = runpy.run_path(str(repo / "scripts/windows/core/build_offline_evaluation.py"))
    pip = helper["pip"]
    installed = helper["installed_versions"]
    work = Path(tempfile.mkdtemp(prefix="windows-core-direct-gui-", dir=runner))
    wheels, lock, records = stage_wheels(args.artifact, work)
    require(helper["wheel_set"](wheels) == records, "EXTRACTED_RUNTIME_WHEEL_METADATA")
    helper["require_lock"](lock, records)
    expected = {str(r["name"]): str(r["version"]) for r in records}
    require(expected["picotoopet-core"] == "2.3.0.dev2"
            and expected["opentelemetry-api"] == "1.45.3"
            and expected["cryptography"] == "50.0.2"
            and next(r["sha256"] for r in records if r["name"] == "picotoopet-core")
            == CORE_WHEEL_SHA, "RUNTIME_PINS")
    # An installer-only venv uses the same pinned archive bootstrap as #786.
    # Do not install pip into, or mutate base site-packages of, the runtime slot.
    installer = helper["venv"](work / "installer", work)
    bootstrap = installed(installer, cwd=work)
    require(bootstrap == {"pip": "25.0.1"}, "INSTALLER_BOOTSTRAP_MISMATCH")
    # The base archive's own site is never a runtime root. Install the exact
    # prior closure to a new standalone-private target, not a venv or user site.
    site = slot / "core-site"
    require(not site.exists(), "DIRECT_GUI_TARGET_NOT_FRESH")
    pip(installer, ["install", "--no-index", "--no-deps", "--no-cache-dir",
                             "--no-compile", "--find-links", str(wheels), "--only-binary=:all:",
                             "--require-hashes", "--target", str(site), "-r", str(lock)], cwd=work)
    observed: dict[str, str] = {}
    for dist in importlib.metadata.distributions(path=[str(site)]):
        key = re.sub(r"[-_.]+", "-", dist.metadata["Name"]).lower()
        require(key not in observed, "TARGET_DUPLICATE_DISTRIBUTION")
        observed[key] = dist.version
    require(observed == expected, "EXACT_TARGET_INSTALLED_METADATA")
    # Reuse pip check with the exact target first, on the measured standalone
    # interpreter. The prior #786 artifact already passed the runtime-only lock.
    check = (
        "import runpy,sys;sys.path.insert(0,sys.argv[1]);"
        "sys.argv=['pip','check'];runpy.run_module('pip',run_name='__main__')"
    )
    helper["run"]([str(installer), "-I", "-B", "-c", check, str(site)], cwd=work, timeout=90)
    require_directory(site)
    require({p.name for p in site.glob("*.pth")} == {"pywin32.pth"}
            and digest(site / "pywin32.pth") == PTH_SHA
            and digest(site / "win32/lib/pywin32_bootstrap.py") == BOOTSTRAP_SHA
            and not (site / "sitecustomize.py").exists()
            and not (site / "usercustomize.py").exists(), "EXACT_SITE_HOOKS")
    final_snapshot = snapshot(slot)
    require([row for row in final_snapshot if row["path"] != "core-site"
             and not row["path"].startswith("core-site/")] == base_snapshot,
            "STANDALONE_BASE_CHANGED")
    child = repo / "tests/integration/windows_core_direct_gui_child.py"
    base_fixture = repo / "tests/integration/windows_core_offline_cpu_fixture.py"
    profile = {
        "schema": "windows_core_direct_gui_fixture.v1",
        "source_head": os.environ["GITHUB_SHA"], "source_ref": REF,
        "artifact_sha256": ZIP_SHA, "artifact_run": "51998149480",
        "runtime_manifest_sha256": MANIFEST_SHA, "runtime_lock_sha256": LOCK_SHA,
        "core_wheel_sha256": CORE_WHEEL_SHA, "python_archive_sha256": ARCHIVE_SHA,
        "slot": str(slot), "pythonw_sha256": digest(slot / "pythonw.exe"),
        "site_target": str(site), "installer_bootstrap": bootstrap,
        "runtime_versions": observed, "github_run_id": os.environ["GITHUB_RUN_ID"],
        "child": str(child), "child_sha256": digest(child),
        "base_fixture": str(base_fixture), "base_fixture_sha256": digest(base_fixture),
        "runtime_root": str(work / "synthetic-core-runtime"),
        "port": 8765, "files": final_snapshot,
        "base_snapshot_sha256": hashlib.sha256(json.dumps(base_snapshot, sort_keys=True,
                                                separators=(",", ":")).encode()).hexdigest(),
    }
    profile_path = work / "launch-profile.json"
    with profile_path.open("x", encoding="utf-8", newline="\n") as output:
        json.dump(profile, output, sort_keys=True, separators=(",", ":"))
        output.write("\n")
    require(profile_path.stat().st_size <= 20 * 1024 * 1024, "PROFILE_SIZE")
    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
        output.write(f"profile={profile_path}\nprofile_sha256={digest(profile_path)}\n")
    print("WINDOWS_CORE_DIRECT_STANDALONE_SLOT=PASS; OFFICIAL_786_OFFLINE_62; NO_RESOLVER")


if __name__ == "__main__":
    main()
