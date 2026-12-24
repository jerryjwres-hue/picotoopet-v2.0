"""Verify a hosted R7 preview against its build receipt, independently of the installer."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import stat
from pathlib import Path
from zipfile import ZipFile

LEAF = "media-native/PicotooPet.LocalEditorialMedia.v1.dll"
EXPECTED = {
    LEAF, "Picotoo Pet AI.exe", "tools/diagnostics/PicotooPet.Desktop.Diagnostics.exe",
    "product-version.txt", "libSkiaSharp.pdb", "tools/connection/CONNECT_MAC_SECURE.vbs",
    "tools/connection/Start-SecureMacTunnel.ps1",
    *("flux-tools/scripts/" + name + ".py" for name in (
        "collect_local_keyframe_outputs", "comfy_png_embedded_evidence",
        "prepare_existing_flux_board_shot", "prepare_local_keyframe_batch",
        "prepare_waiting_keyframe_round", "qwen_reference_bindings",
        "recover_comfy_keyframe_workflow", "run_existing_flux_board_batch")),
}


def need(cond, reason):
    if not cond:
        raise ValueError(reason)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def reparse(path):
    s = path.lstat()
    return stat.S_ISLNK(s.st_mode) or bool(getattr(s, "st_file_attributes", 0) & 0x400)


def verify_native_leaf(root: Path, entries: list, sha: str, size: int):
    need(isinstance(sha, str) and re.fullmatch("[0-9a-f]{64}", sha)
         and type(size) is int and 0 < size <= 8 * 1024 * 1024, "invalid compiler receipt")
    names = [e["path"] for e in entries]
    need(all(isinstance(p, str) and p and "\\" not in p and ":" not in p
             and all(part not in ("", ".", "..") for part in p.split("/")) for p in names),
         "invalid payload name")
    need(len({p.casefold() for p in names}) == len(names), "duplicate manifest path")
    need([p for p in names if p.casefold().endswith(".dll")] == [LEAF], "not exactly one reviewed DLL")
    declared = entries[names.index(LEAF)]
    need(declared["sha256"] == sha and type(declared["size_bytes"]) is int
         and declared["size_bytes"] == size, "manifest/compile receipt disagreement")
    folder, item = root / "media-native", root / LEAF
    need(root.is_dir() and not reparse(root) and folder.is_dir() and not reparse(folder), "missing native folder")
    need(sorted(p.name for p in folder.iterdir()) == [item.name], "unexpected/missing native folder leaf")
    need(item.is_file() and not reparse(item) and item.stat().st_size == size and digest(item) == sha,
         "native DLL changed")
    on_disk = set()
    for directory, dirs, files in os.walk(root, followlinks=False):
        here = Path(directory)
        need(all(not reparse(here / name) for name in dirs + files), "payload link not allowed")
        on_disk.update((here / f).relative_to(root).as_posix() for f in files if f.lower().endswith(".dll"))
    need(on_disk == {LEAF}, "unlisted extra DLL")


def verify_package(release: Path, receipt: Path):
    build = json.loads(receipt.read_text(encoding="utf-8-sig"))
    work = release / "work"
    raw = (work / "release-manifest.json").read_bytes()
    manifest = json.loads(raw.decode("utf-8-sig"))
    need(os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
         and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
         and os.environ.get("GITHUB_REF") == "refs/heads/validation/r7-offline-editorial-player-20261224"
         and manifest["source_head"] == os.environ["GITHUB_SHA"] == build["source_head"]
         and manifest["validation_scope"] == "windows-ui-preview" and manifest["full_release"] is False,
         "wrong artifact provenance")
    files = manifest["files"]
    root = work / "payload"
    verify_native_leaf(root, files, build["sha256"], build["size_bytes"])
    need({e["path"] for e in files} == EXPECTED, "historical payload allowlist changed")
    need({p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file()} == EXPECTED, "stage drift")
    for e in files:
        p = root / e["path"]
        need(p.stat().st_size == e["size_bytes"] and digest(p) == e["sha256"], "staged file changed")
    archives = list(release.glob("PicotooPet-Phase2-Windows-Prebuilt-*.zip"))
    need(len(archives) == 1, "expected one package")
    with ZipFile(archives[0]) as z:
        manifest_names = [i.filename for i in z.infolist() if i.filename.endswith("/release-manifest.json")]
        need(len(manifest_names) == 1 and manifest_names[0].count("/") == 1, "ambiguous archive manifest")
        base = manifest_names[0].split("/")[0]
        need(base == archives[0].stem and z.read(manifest_names[0]) == raw, "zip manifest changed")
        names = [i.filename for i in z.infolist()]
        need(all("\\" not in n and ":" not in n and n.startswith(base + "/")
                 and all(s not in ("", ".", "..") for s in n.rstrip("/").split("/")) for n in names)
             and len({n.rstrip("/").casefold() for n in names}) == len(names), "ambiguous archive path")
        prefix = base + "/payload/"
        inner = {i.filename[len(prefix):] for i in z.infolist() if i.filename.startswith(prefix) and not i.is_dir()}
        need(inner == EXPECTED, "unexpected ZIP payload")
        need({n for n in names if n.casefold().endswith((".exe", ".dll"))}
             == {prefix + p for p in EXPECTED if p.casefold().endswith((".exe", ".dll"))},
             "unexpected executable outside payload")
        for e in files:
            info = z.getinfo(prefix + e["path"])
            need(info.file_size == e["size_bytes"], "ZIP size drift")
            with z.open(info) as stream:
                need(hashlib.file_digest(stream, "sha256").hexdigest() == e["sha256"], "ZIP digest drift")
    print(f"R7_OFFICIAL_PACKAGE_NATIVE_RECEIPT=PASS; FILES={len(EXPECTED)}; NATIVE_DLLS=1; USER_EXES_ADDED=0")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("release", type=Path)
    parser.add_argument("receipt", type=Path)
    args = parser.parse_args()
    verify_package(args.release, args.receipt)
