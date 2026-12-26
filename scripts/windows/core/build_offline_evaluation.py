"""Build a Windows Core *evaluation-only* hashed offline wheelhouse on hosted CI.

The resolver runs only on a separately approved hosted Windows x64 workflow.
There is no tracked Windows dependency lock yet: the resolver freezes the
actual complete wheel sets, not guessed versions/hashes or a user UV cache.
Every subsequent install is offline and hash-required. No local installer,
worker, production credential, user DB, model, or GPU is invoked.
"""
from __future__ import annotations

import argparse
import hashlib
import http.client
import json
import os
import platform
import re
import stat
import struct
import subprocess
import sys
import tempfile
from email.parser import BytesParser
from pathlib import Path
from urllib.parse import quote
from zipfile import ZipFile

_SOURCE_PARENT = "c4985ff2e8098f5359c2c16b02ce89757babcb9b"
_CORE_TREE = "707e8e8dfd7e38a4936f76f0343dcb2134555057"
_PYPROJECT_BLOB = "048ff971e9bb6214a8a02f67b5a4d5f4bb9dfc3d"
_PYTHON_VERSION = (3, 12, 13)
_BUILD_REQUIREMENT = "uv_build>=0.11,<0.12"
_TEST_REQUIREMENT = "pytest==9.1.1"
_ROOT_PACKAGE = "picotoopet-core"
_PACKAGE_VERSION = "2.3.0.dev2"
_EVALUATION_REF = "refs/heads/validation/windows-core-offline-eval-20261226-r2"
_PUBLIC_INDEX = "https://pypi.org/simple"
_REPOSITORY = "jerryjwres-hue/picotoopet-v2.0"
_PYTHON_ARCHIVE = "cpython-3.12.13+20260510-x86_64-pc-windows-msvc-install_only.tar.gz"
_PYTHON_ARCHIVE_BYTES = 45962574
_PYTHON_ARCHIVE_SHA256 = "346dfbcb95171dd6d1275e6f8cb2e656cc15cb054c399ae54db57bfad4b1a60f"


def require(condition: bool, message: str) -> None:
    if not condition:
        raise RuntimeError(message)


def child_environment(cwd: Path) -> dict[str, str]:
    # Allow only ordinary OS/bootstrap and hosted provenance variables. Never
    # pass inherited action credentials, proxy settings, provider keys, extra
    # indexes, package-manager auth/config or an application/user profile.
    allowed = {
        "SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "COMSPEC", "PATHEXT", "PATH",
        "TEMP", "TMP",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432", "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "OS", "USERNAME",
        "GITHUB_ACTIONS", "GITHUB_REF", "RUNNER_TEMP", "RUNNER_OS", "RUNNER_ARCH",
        "RUNNER_ENVIRONMENT",
    }
    env = {k: v for k, v in os.environ.items() if k.upper() in allowed}
    profile = cwd / "isolated-user"
    profile.mkdir(exist_ok=True)
    roaming = profile / "Roaming"
    local = profile / "Local"
    roaming.mkdir(exist_ok=True)
    local.mkdir(exist_ok=True)
    env.update({
        "HOME": str(profile),
        "USERPROFILE": str(profile),
        "APPDATA": str(roaming),
        "LOCALAPPDATA": str(local),
        "PIP_CONFIG_FILE": os.devnull,
        "PIP_DISABLE_PIP_VERSION_CHECK": "1",
        "PIP_NO_INPUT": "1",
        "PIP_KEYRING_PROVIDER": "disabled",
        "PYTHONNOUSERSITE": "1",
        "PYTHONDONTWRITEBYTECODE": "1",
        "PYTEST_DISABLE_PLUGIN_AUTOLOAD": "1",
    })
    return env


def run(args: list[str], *, cwd: Path, timeout: int) -> None:
    subprocess.run(args, check=True, cwd=cwd, env=child_environment(cwd), timeout=timeout)


def pip(python: Path, args: list[str], *, cwd: Path, timeout: int = 900) -> None:
    run([str(python), "-I", "-B", "-m", "pip",
         "--disable-pip-version-check", "--no-input", *args], cwd=cwd, timeout=timeout)


def venv(root: Path, work: Path) -> Path:
    require(not root.exists(), "VENV_ALREADY_EXISTS")
    run([sys.executable, "-I", "-B", "-m", "venv", str(root)], cwd=work, timeout=120)
    python = root / "Scripts" / "python.exe"
    require(python.is_file(), "VENV_PYTHON_MISSING")
    return python


def regular(path: Path) -> bool:
    info = path.lstat()
    return (
        stat.S_ISREG(info.st_mode)
        and not (getattr(info, "st_file_attributes", 0) & 0x400)
        and info.st_nlink == 1
    )


def sha256_file(path: Path) -> str:
    require(regular(path), "ARTIFACT_FILE_NOT_ORDINARY")
    with path.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest()


def canonical_name(name: str) -> str:
    require(bool(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,127}", name)),
            "WHEEL_DISTRIBUTION_INVALID")
    return re.sub(r"[-_.]+", "-", name).lower()


def wheel_record(path: Path) -> dict[str, str | int]:
    require(regular(path) and bool(re.fullmatch(r"[A-Za-z0-9_.+-]+\.whl", path.name)),
            "NON_WHEEL_OR_UNSAFE_WHEEL_NAME")
    parts = path.name[:-4].rsplit("-", 3)
    require(len(parts) == 4, "WHEEL_TAG_INVALID")
    # pip resolves on the actual CPython 3.12 x64 runner, and the fresh
    # offline install verifies interpreter/ABI compatibility. Never admit
    # Mac/Linux/32-bit wheels (including additional platform tags).
    platforms = parts[-1].split(".")
    require(all(p in ("any", "win_amd64") for p in platforms), "NON_WINDOWS_WHEEL")
    with ZipFile(path) as archive:
        entries = archive.infolist()
        require(0 < len(entries) <= 100000, "WHEEL_ENTRY_LIMIT")
        names = [entry.filename for entry in entries]
        require(len(names) == len(set(names)), "WHEEL_DUPLICATE_ENTRY")
        metadata = [entry for entry in entries if entry.filename.endswith(".dist-info/METADATA")]
        require(len(metadata) == 1 and 0 < metadata[0].file_size <= 1024 * 1024,
                "WHEEL_METADATA_INVALID")
        message = BytesParser().parsebytes(archive.read(metadata[0]))
    require(len(message.get_all("Name", [])) == len(message.get_all("Version", [])) == 1,
            "WHEEL_METADATA_IDENTITY_INVALID")
    # PEP 508 direct references are not part of this public-index-only closure.
    # Reject even inactive markers or extras containing them before installation.
    require(all("@" not in value and "://" not in value
                for value in message.get_all("Requires-Dist", [])),
            "WHEEL_DIRECT_DEPENDENCY_REFERENCE")
    name = canonical_name(message["Name"])
    version = message["Version"]
    require(bool(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.!+_-]{0,127}", version)),
            "WHEEL_VERSION_INVALID")
    identity = parts[0].split("-")
    require(len(identity) in (2, 3) and canonical_name(identity[0]) == name
            and identity[1] == version, "WHEEL_FILENAME_DISTRIBUTION_MISMATCH")
    return {
        "file": path.name, "name": name, "version": version,
        "bytes": path.stat().st_size, "sha256": sha256_file(path),
    }


def wheel_set(directory: Path) -> list[dict[str, str | int]]:
    files = sorted(directory.iterdir(), key=lambda p: p.name)
    require(0 < len(files) <= 512, "WHEEL_SET_LIMIT")
    records = [wheel_record(path) for path in files]
    require(len({r["name"] for r in records}) == len(records), "WHEEL_DISTRIBUTION_DUPLICATE")
    require(len({str(r["file"]).casefold() for r in records}) == len(records),
            "WHEEL_CASE_ALIAS")
    return sorted(records, key=lambda r: str(r["name"]))


def verify_pypi(records: list[dict[str, str | int]], *, project: dict | None = None) -> None:
    # A configured index alone does not prove wheel origin. Verify the exact
    # resolved public file by version, filename, length and SHA-256 against
    # official PyPI JSON using direct TLS (no proxy/redirect or credentials).
    for record in records:
        if project is not None and record["name"] == _ROOT_PACKAGE:
            require(record == project, "LOCAL_PROJECT_WHEEL_CHANGED")
            continue
        name = str(record["name"])
        version = str(record["version"])
        path = f"/pypi/{quote(name, safe='')}/{quote(version, safe='')}/json"
        client = http.client.HTTPSConnection("pypi.org", timeout=30)
        try:
            client.request("GET", path, headers={"Accept": "application/json"})
            response = client.getresponse()
            require(response.status == 200, "PYPI_METADATA_NOT_FOUND")
            raw = response.read(8 * 1024 * 1024 + 1)
            require(len(raw) <= 8 * 1024 * 1024, "PYPI_METADATA_LIMIT")
            metadata = json.loads(raw)
            require(canonical_name(metadata["info"]["name"]) == name
                    and metadata["info"]["version"] == version,
                    "PYPI_RELEASE_IDENTITY_MISMATCH")
            matches = [entry for entry in metadata["urls"]
                       if entry["filename"] == record["file"]]
            require(len(matches) == 1
                    and matches[0]["packagetype"] == "bdist_wheel"
                    and matches[0]["size"] == record["bytes"]
                    and matches[0]["digests"]["sha256"] == record["sha256"],
                    "PYPI_FILE_IDENTITY_MISMATCH")
        finally:
            client.close()


def write_lock(path: Path, records: list[dict[str, str | int]]) -> None:
    text = "".join(f'{r["name"]}=={r["version"]} --hash=sha256:{r["sha256"]}\n' for r in records)
    with path.open("x", encoding="utf-8", newline="\n") as handle:
        handle.write(text)


def require_lock(path: Path, records: list[dict[str, str | int]]) -> None:
    require(regular(path), "LOCK_NOT_ORDINARY")
    expected = "".join(
        f'{r["name"]}=={r["version"]} --hash=sha256:{r["sha256"]}\n' for r in records
    ).encode("utf-8")
    require(path.read_bytes() == expected, "LOCK_WHEEL_MISMATCH")


def offline_install(python: Path, wheels: Path, lock: Path, *, cwd: Path) -> None:
    records = wheel_set(wheels)
    require_lock(lock, records)
    # The exact complete set is already explicit. Do not consult dependency
    # URLs or indexes while installing; pip check below verifies the closure.
    pip(python, ["install", "--no-index", "--no-deps", "--no-cache-dir",
                 "--find-links", str(wheels), "--only-binary=:all:",
                 "--require-hashes", "-r", str(lock)], cwd=cwd)
    pip(python, ["check"], cwd=cwd, timeout=90)


def build_project_wheel(
    builder: Path, record: dict[str, str | int], wheelhouse: Path,
    repo: Path, project_dist: Path, *, cwd: Path,
) -> None:
    # uv_build 0.11.33 resolves its native backend via shutil.which, not the
    # location of its imported shim. Keep the project build in the same fresh
    # venv and sanitized environment, but admit only its measured executable.
    scripts = builder.parent
    ordinary_directory(scripts)
    executable = scripts / "uv-build.exe"
    require(regular(executable), "BUILDER_UV_EXECUTABLE_NOT_ORDINARY")
    wheel = wheelhouse / str(record["file"])
    require(sha256_file(wheel) == record["sha256"], "BUILDER_WHEEL_CHANGED")
    member = f'uv_build-{record["version"]}.data/scripts/uv-build.exe'
    with ZipFile(wheel) as archive:
        entries = [entry for entry in archive.infolist() if entry.filename == member]
        require(len(entries) == 1 and not entries[0].is_dir()
                and 0 < entries[0].file_size <= 64 * 1024 * 1024,
                "BUILDER_UV_WHEEL_EXECUTABLE_MISSING")
        with archive.open(entries[0]) as source:
            digest = hashlib.file_digest(source, "sha256").hexdigest()
        require(executable.stat().st_size == entries[0].file_size
                and sha256_file(executable) == digest, "BUILDER_UV_EXECUTABLE_MISMATCH")
    env = child_environment(cwd)
    windows = Path(env["SYSTEMROOT"])
    require(windows.is_absolute(), "BUILDER_SYSTEMROOT_NOT_ABSOLUTE")
    ordinary_directory(windows)
    ordinary_directory(windows / "System32")
    env["PATH"] = os.pathsep.join((str(scripts), str(windows / "System32"), str(windows)))
    env["PATHEXT"] = ".EXE"
    env["NoDefaultCurrentDirectoryInExePath"] = "1"
    lookup = (
        "import pathlib,shutil,sys;"
        "actual=shutil.which('uv-build');"
        "assert actual is not None and pathlib.Path(actual).resolve(strict=True)"
        "==pathlib.Path(sys.argv[1]).resolve(strict=True), 'EXACT_UV_BUILD_LOOKUP_FAILED'"
    )
    # Probe with the exact same interpreter/environment as the subsequent PEP
    # 517 call. A missing or unexpectedly resolved executable denies the build.
    subprocess.run([str(builder), "-I", "-B", "-c", lookup, str(executable)],
                   check=True, cwd=cwd, env=env, timeout=60)
    print("WINDOWS_CORE_BUILDER_UV_EXECUTABLE=PASS; OWN_VENV_WHEEL_HASH; EXACT_LOOKUP")
    subprocess.run(
        [str(builder), "-I", "-B", "-m", "pip", "--disable-pip-version-check",
         "--no-input", "wheel", "--no-index", "--no-build-isolation", "--no-deps",
         "--wheel-dir", str(project_dist), str(repo)],
        check=True, cwd=cwd, env=env, timeout=900,
    )

def versions(records: list[dict[str, str | int]]) -> dict[str, str]:
    return {str(r["name"]): str(r["version"]) for r in records}


def pip_version(python: Path, work: Path) -> str:
    raw = subprocess.check_output(
        [str(python), "-I", "-B", "-c",
         "import importlib.metadata as m; print(m.version('pip'))"],
        cwd=work, env=child_environment(work), timeout=60,
    )
    value = raw.decode("ascii").strip()
    require(bool(re.fullmatch(r"[0-9][A-Za-z0-9.!+_-]{0,63}", value)), "PIP_VERSION_INVALID")
    return value


def installed_versions(python: Path, *, cwd: Path) -> dict[str, str]:
    code = (
        "import importlib.metadata as m,json;"
        "print(json.dumps([(d.metadata['Name'],d.version) for d in m.distributions()]))"
    )
    raw = subprocess.check_output([str(python), "-I", "-B", "-c", code],
                                  cwd=cwd, env=child_environment(cwd), timeout=60)
    require(len(raw) <= 1024 * 1024, "INSTALLED_METADATA_LIMIT")
    rows = json.loads(raw)
    require(isinstance(rows, list) and len(rows) <= 1025, "INSTALLED_METADATA_INVALID")
    actual: dict[str, str] = {}
    for name, version in rows:
        key = canonical_name(name)
        require(key not in actual and isinstance(version, str), "INSTALLED_DUPLICATE_DISTRIBUTION")
        actual[key] = version
    return actual


def bootstrap_versions(python: Path, *, cwd: Path) -> dict[str, str]:
    actual = installed_versions(python, cwd=cwd)
    # CPython 3.12 venv bootstrap seeds only pip. Measure, do not assume its pin.
    require(set(actual) == {"pip"}, "FRESH_VENV_BOOTSTRAP_UNEXPECTED")
    return actual


def verify_installed(python: Path, expected: dict[str, str], *, cwd: Path) -> None:
    require(installed_versions(python, cwd=cwd) == expected, "INSTALLED_LOCK_MISMATCH")


def ordinary_directory(path: Path) -> None:
    info = path.lstat()
    require(
        stat.S_ISDIR(info.st_mode) and not (getattr(info, "st_file_attributes", 0) & 0x400),
        "PACKAGE_DIRECTORY_NOT_ORDINARY",
    )


def file_manifest(package: Path) -> list[dict[str, str | int]]:
    # Exact fixed layout, no recursive walk into an unexpected directory/junction.
    ordinary_directory(package)
    root_files = {"build.lock", "runtime.lock", "acceptance.lock",
                  "acceptance-runtime-constraints.txt", "SCOPE.txt"}
    allowed_root = root_files | {"payload", "manifest.json"}
    root_names = {entry.name for entry in package.iterdir()}
    require(root_files | {"payload"} <= root_names <= allowed_root, "PACKAGE_ROOT_MEMBERSHIP")
    payload = package / "payload"
    ordinary_directory(payload)
    directory_names = {f"{name}-wheelhouse" for name in ("build", "runtime", "acceptance")}
    require({entry.name for entry in payload.iterdir()} == directory_names,
            "PACKAGE_PAYLOAD_MEMBERSHIP")
    files = [package / name for name in root_files]
    for name in sorted(directory_names):
        directory = payload / name
        ordinary_directory(directory)
        wheel_set(directory)
        files.extend(directory.iterdir())
    rows = [
        {"path": path.relative_to(package).as_posix(), "bytes": path.stat().st_size,
         "sha256": sha256_file(path)}
        for path in sorted(files, key=lambda p: p.as_posix())
    ]
    require(len(rows) > 0 and len(rows) <= 1550, "PACKAGE_FILE_LIMIT")
    require(len({str(row["path"]).casefold() for row in rows}) == len(rows),
            "PACKAGE_PATH_ALIAS")
    return rows

def require_manifest(package: Path, manifest: dict) -> None:
    path = package / "manifest.json"
    require(regular(path), "MANIFEST_NOT_ORDINARY")
    require(json.loads(path.read_text(encoding="utf-8")) == manifest, "MANIFEST_CHANGED")
    require(file_manifest(package) == manifest["files"], "PACKAGE_HASH_SET_CHANGED")
    for name in ("build", "runtime", "acceptance"):
        records = wheel_set(package / "payload" / f"{name}-wheelhouse")
        require(records == manifest["wheels"][name], "WHEEL_SET_CHANGED")
        require_lock(package / f"{name}.lock", records)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repo", type=Path, required=True)
    parser.add_argument("--head", required=True)
    args = parser.parse_args()
    require(
        os.environ.get("GITHUB_ACTIONS") == "true"
        and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
        and os.environ.get("RUNNER_OS") == "Windows"
        and os.environ.get("RUNNER_ARCH") == "X64"
        and os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
        and os.environ.get("GITHUB_REF") == _EVALUATION_REF
        and os.environ.get("GITHUB_SHA") == args.head
        and os.environ.get("GITHUB_WORKFLOW_SHA") == args.head
        and os.environ.get("GITHUB_REPOSITORY") == _REPOSITORY
        and os.environ.get("GITHUB_RUN_ATTEMPT") == "1"
        and bool(re.fullmatch(r"[0-9]+", os.environ.get("GITHUB_RUN_ID", "")))
        and bool(re.fullmatch(r"[0-9a-f]{40}", args.head))
        and sys.platform == "win32" and sys.version_info[:3] == _PYTHON_VERSION
        and struct.calcsize("P") == 8 and platform.machine().lower() in ("amd64", "x86_64"),
        "HOSTED_EXACT_WINDOWS_CORE_EVALUATION_ONLY",
    )
    repo = args.repo.resolve(strict=True)
    runner_temp = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    require(repo == Path(os.environ["GITHUB_WORKSPACE"]).resolve(strict=True), "WRONG_REPO")
    archive = Path(os.environ["WINDOWS_CORE_PYTHON_ARCHIVE"])
    interpreter_root = Path(os.environ["WINDOWS_CORE_PYTHON_ROOT"]).resolve(strict=True)
    require(interpreter_root.is_relative_to(runner_temp)
            and archive.resolve(strict=True).parent == interpreter_root
            and archive.name == _PYTHON_ARCHIVE
            and archive.stat().st_size == _PYTHON_ARCHIVE_BYTES
            and sha256_file(archive) == _PYTHON_ARCHIVE_SHA256
            and Path(sys.executable).resolve(strict=True) == interpreter_root / "python/python.exe",
            "PINNED_PYTHON_ARCHIVE_OR_EXE_MISMATCH")
    work = Path(tempfile.mkdtemp(prefix="windows-core-offline-evaluation-", dir=runner_temp))
    package = work / "package"
    payload = package / "payload"
    payload.mkdir(parents=True)
    directories = {name: payload / f"{name}-wheelhouse" for name in
                   ("build", "runtime", "acceptance")}
    for directory in directories.values():
        directory.mkdir()
    builder = venv(work / "builder", work)
    builder_bootstrap = bootstrap_versions(builder, cwd=work)
    resolver = ["download", "--no-cache-dir", "--only-binary=:all:",
                "--index-url", _PUBLIC_INDEX, "--dest"]
    # The only online phase. Freeze actual resolved/build inputs; no guessed
    # lock or fallback to a machine's preexisting packages/cache.
    pip(builder, [*resolver, str(directories["build"]), _BUILD_REQUIREMENT], cwd=work)
    build_records = wheel_set(directories["build"])
    require("uv-build" in versions(build_records), "BUILD_BACKEND_MISSING")
    verify_pypi(build_records)
    write_lock(package / "build.lock", build_records)
    offline_install(builder, directories["build"], package / "build.lock", cwd=work)
    verify_installed(builder, builder_bootstrap | versions(build_records), cwd=work)
    project_dist = work / "project-dist"
    project_dist.mkdir()
    build_record = next(record for record in build_records if record["name"] == "uv-build")
    build_project_wheel(builder, build_record, directories["build"], repo, project_dist, cwd=work)
    project = wheel_set(project_dist)
    require(len(project) == 1 and versions(project) == {_ROOT_PACKAGE: _PACKAGE_VERSION},
            "PROJECT_WHEEL_IDENTITY_MISMATCH")
    pip(builder, [*resolver, str(directories["runtime"]),
                  str(project_dist / str(project[0]["file"]))], cwd=work)
    runtime_records = wheel_set(directories["runtime"])
    runtime_versions = versions(runtime_records)
    require(runtime_versions.get(_ROOT_PACKAGE) == _PACKAGE_VERSION
            and runtime_versions.get("cryptography") == "50.0.2"
            and runtime_versions.get("opentelemetry-api") == "1.45.3",
            "PINNED_RUNTIME_DEPENDENCIES_MISSING")
    require(next(r for r in runtime_records if r["name"] == _ROOT_PACKAGE) == project[0],
            "PROJECT_WHEEL_REPLACED")
    verify_pypi(runtime_records, project=project[0])
    write_lock(package / "runtime.lock", runtime_records)
    constraints = package / "acceptance-runtime-constraints.txt"
    constraints.write_text(
        "".join(f"{name}=={version}\n" for name, version in sorted(runtime_versions.items())),
        encoding="utf-8", newline="\n",
    )
    pip(builder, [*resolver, str(directories["acceptance"]), "--constraint",
                  str(constraints), _TEST_REQUIREMENT], cwd=work)
    acceptance_records = wheel_set(directories["acceptance"])
    acceptance_versions = versions(acceptance_records)
    runtime_by_name = {record["name"]: record for record in runtime_records}
    require(all(runtime_by_name.get(record["name"], record) == record
                for record in acceptance_records), "ACCEPTANCE_REPLACES_RUNTIME")
    verify_pypi(acceptance_records)
    write_lock(package / "acceptance.lock", acceptance_records)
    # End public resolution. The artifact contains separately labelled build,
    # runtime and acceptance wheelhouses; a user installer is not included.
    (package / "SCOPE.txt").write_text(
        "WINDOWS CORE OFFLINE EVALUATION ONLY\n"
        "No production/owner authority, deployment, installation or GPU permission.\n"
        "Runtime lock: runtime.lock + payload/runtime-wheelhouse only.\n"
        "Verified CPython 3.12.13 x64 required separately; interpreter archive not included.\n"
        "Build/acceptance wheelhouses are non-runtime evidence.\n",
        encoding="utf-8", newline="\n",
    )
    manifest = {
        "schema": "windows_core_offline_evaluation.v1",
        "source_head": args.head, "source_parent": _SOURCE_PARENT, "core_tree": _CORE_TREE,
        "pyproject_blob": _PYPROJECT_BLOB, "python_version": "3.12.13",
        "github_repository": _REPOSITORY, "github_ref": _EVALUATION_REF,
        "github_run_id": os.environ["GITHUB_RUN_ID"], "github_run_attempt": 1,
        "python_distribution": "Astral python-build-standalone 20260510 non-stripped install_only",
        "python_archive_file": _PYTHON_ARCHIVE, "python_archive_bytes": _PYTHON_ARCHIVE_BYTES,
        "python_archive_sha256": _PYTHON_ARCHIVE_SHA256,
        "python_archive_asset_id": 416919182,
        "third_party_origin": "official PyPI JSON exact file metadata",
        "venv_bootstrap_distributions": builder_bootstrap,
        "python_executable_sha256": sha256_file(Path(sys.executable)),
        "platform": "win_amd64", "builder_pip_version": pip_version(builder, work),
        "runtime_distribution": _ROOT_PACKAGE,
        "runtime_version": _PACKAGE_VERSION, "user_install_allowed": False,
        "production_authority": False,
        "wheels": {"build": build_records, "runtime": runtime_records,
                   "acceptance": acceptance_records},
        "files": file_manifest(package),
    }
    (package / "manifest.json").write_text(
        json.dumps(manifest, sort_keys=True, indent=2) + "\n", encoding="utf-8", newline="\n",
    )
    require_manifest(package, manifest)

    runtime = venv(work / "runtime-acceptance", work)
    runtime_bootstrap = bootstrap_versions(runtime, cwd=work)
    require(runtime_bootstrap == builder_bootstrap, "RUNTIME_BOOTSTRAP_CHANGED")
    offline_install(runtime, directories["runtime"], package / "runtime.lock", cwd=work)
    verify_installed(runtime, runtime_bootstrap | runtime_versions, cwd=work)
    # Shipping full create_app via actual installed wheel, ephemeral CPU-only
    # loopback and disposable SQLite. No editable install/PYTHONPATH.
    run([str(runtime), "-I", "-B",
         str(repo / "tests/integration/windows_core_offline_cpu_fixture.py"),
         "--root", str(work / "synthetic-core-runtime")], cwd=work, timeout=60)
    require_manifest(package, manifest)

    # Test tools never satisfy missing runtime requirements: the first clean
    # runtime-only venv already passed. A separate clean test venv uses both
    # offline locks, verifies runtime versions unchanged, and reuses real TCP
    # rejection fixtures and installed shipping task API tests.
    test_python = venv(work / "existing-tests", work)
    test_bootstrap = bootstrap_versions(test_python, cwd=work)
    require(test_bootstrap == builder_bootstrap, "ACCEPTANCE_BOOTSTRAP_CHANGED")
    offline_install(test_python, directories["runtime"], package / "runtime.lock", cwd=work)
    offline_install(test_python, directories["acceptance"], package / "acceptance.lock", cwd=work)
    verify_installed(test_python, test_bootstrap | runtime_versions | acceptance_versions, cwd=work)
    run([str(test_python), "-I", "-B", "-m", "pytest", "-q",
         "--basetemp", str(work / "pytest-temp"),
         str(repo / "tests/production/test_v11_admission_tcp_negatives.py"),
         str(repo / "tests/integration/api/test_task_visibility.py"),
         str(repo / "tests/test_package_baseline.py")], cwd=work, timeout=420)
    require_manifest(package, manifest)
    print("WINDOWS_CORE_OFFLINE_EVALUATION=PASS; CPU_LOOPBACK_ONLY; NO_LIVE_AUTHORITY")
    print(f"WINDOWS_CORE_WHEEL_MANIFEST_SHA256={sha256_file(package / 'manifest.json')}")
    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
        output.write(f"package_root={package}\n")


if __name__ == "__main__":
    main()
