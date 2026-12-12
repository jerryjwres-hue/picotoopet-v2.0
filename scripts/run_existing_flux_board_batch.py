#!/usr/bin/env python3
"""Explicit Windows-only execution of a frozen FLUX creative-draft batch.

The SHA-pinned historical runner retains its original graph and private Comfy
startup. No Core approval, production lease, public endpoint or model download.
A durable local marker and existing GPU lock prevent uncertain retries.
"""
from __future__ import annotations

import argparse
from contextlib import contextmanager
import ctypes
import hashlib
import json
import re
import os
from pathlib import Path, PureWindowsPath
import socket
import stat
import subprocess
import sys

# 01. The deployed tools are a closed scripts directory, not imports from
#     the current working directory or a user-supplied PYTHONPATH.
sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import prepare_existing_flux_board_shot as bridge
from collect_local_keyframe_outputs import collect_flux_batch

# 01. Exact historical production component paths; no caller-controlled
#     executable or remote endpoint. A different installation needs local verification.
# P0-A: no second hard-coded installation path. The ComfyUI root and its Python
# are read from the SHA-pinned historical runner itself (its own COMFY / PY
# constants), so this bridge can never disagree with the runner it launches.
_RUNNER_PATH_LINE = re.compile(r'^(COMFY|PY) = Path\(r"([^"\r\n]+)"\)\s*$', re.MULTILINE)


def runner_installation_paths(raw: bytes) -> tuple[Path, Path]:
    """Return (comfy_root, python) declared by the verified original runner."""
    found: dict[str, list[str]] = {"COMFY": [], "PY": []}
    for name, value in _RUNNER_PATH_LINE.findall(raw.decode("utf-8")):
        found[name].append(value)
    if any(len(values) != 1 for values in found.values()) or not all(
            PureWindowsPath(values[0]).is_absolute() for values in found.values()):
        raise ValueError("FLUX_DRAFT_RUNNER_PATHS_INVALID")
    return Path(found["COMFY"][0]), Path(found["PY"][0])


def _safe_path(path: Path) -> Path:
    # 02. Windows junctions are not necessarily reported as symlinks.
    path = path.absolute()
    for item in (*reversed(path.parents), path):
        try:
            facts = item.lstat()
        except FileNotFoundError:
            continue
        if stat.S_ISLNK(facts.st_mode) or (
            getattr(facts, "st_file_attributes", 0) & 0x400
        ):
            raise ValueError("FLUX_DRAFT_REPARSE_PATH")
    return path


def _hash(path: Path) -> str:
    return bridge._sha(bridge._read_regular(_safe_path(path)))


def _write_new(path: Path, raw: bytes) -> None:
    with path.open("xb") as handle:
        handle.write(raw)
        handle.flush()
        os.fsync(handle.fileno())


@contextmanager
def _windows_handle(path: Path, *, write: bool, create: bool, share: int):
    # 03. Same Windows mandatory share semantics as the C# GPU lock.
    #     Open handles are never inherited by the renderer subprocess.
    import msvcrt
    from ctypes import wintypes
    create_file = ctypes.WinDLL("kernel32", use_last_error=True).CreateFileW
    create_file.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                            ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    create_file.restype = wintypes.HANDLE
    access = 0x80000000 | (0x40000000 if write else 0)
    handle = create_file(str(_safe_path(path)), access, share, None,
                         4 if create else 3, 0x80, None)
    if handle == ctypes.c_void_p(-1).value:
        raise OSError(ctypes.get_last_error(), "FLUX_DRAFT_LOCK_UNAVAILABLE")
    flags = os.O_BINARY | (os.O_RDWR if write else os.O_RDONLY)
    try:
        descriptor = msvcrt.open_osfhandle(handle, flags)
    except Exception:
        close = ctypes.WinDLL("kernel32", use_last_error=True).CloseHandle
        close.argtypes = [wintypes.HANDLE]
        close(handle)
        raise
    with os.fdopen(descriptor, "r+b" if write else "rb") as stream:
        yield stream


def _require_idle_journal(root: Path) -> None:
    # 04. The existing Worker owns canonical production journal records.
    #     Unknown, corrupt or unresolved entries all prevent draft execution.
    for path in root.glob("*.submission.json"):
        value = bridge._read_json(_safe_path(path))
        job, task = value.get("JobId"), value.get("TaskId")
        if (not isinstance(job, str) or not job or not isinstance(task, str) or not task
            or path.name != hashlib.sha256(f"{job}\n{task}".encode()).hexdigest() + ".submission.json"
            or value.get("Phase") != "Settled"
            or any(not isinstance(value.get(k), str) or not bridge.SHA_PATTERN.fullmatch(value[k])
                   for k in ("PlanDigest", "GraphDigest"))):
            raise ValueError("FLUX_DRAFT_PRODUCTION_PENDING")


def _require_ports_idle() -> None:
    # 05. Never start a second Comfy server beside an existing 8188/8190
    #     process; the original runner also enforces its VRAM threshold.
    for port in (8188, 8190):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
            sock.settimeout(1)
            if sock.connect_ex(("127.0.0.1", port)) == 0:
                raise ValueError("FLUX_DRAFT_COMFY_ALREADY_RUNNING")


def stage_inputs(*, batch_dir: Path, runner: Path, stage: Path, comfy_input: Path) -> dict:
    """Copy only prepared and rehashed assets into a fresh runner namespace."""
    # 06. Never execute changed source or trust caller-provided graph JSON.
    raw = bridge._read_regular(_safe_path(runner), max_bytes=128_000)
    if bridge._sha(raw) != bridge.RUNNER_SHA256:
        raise ValueError("FLUX_DRAFT_RUNNER_CHANGED")
    batch = bridge._read_json(_safe_path(batch_dir / "batch_manifest.json"))
    jobs_raw = bridge._read_regular(_safe_path(batch_dir / "flux_board_jobs.json"), max_bytes=256_000)
    if bridge._sha(jobs_raw) != batch["runner_jobs_sha256"]:
        raise ValueError("FLUX_DRAFT_JOBS_CHANGED")
    jobs = json.loads(jobs_raw, object_pairs_hook=bridge._json_pairs)
    if jobs["out"] != batch["runner_output_directory"] or len(jobs["jobs"]) != len(batch["shots"]):
        raise ValueError("FLUX_DRAFT_JOB_SCOPE_MISMATCH")
    staged: dict[str, str] = {}
    names: dict[str, str] = {}
    for record, job in zip(batch["shots"], jobs["jobs"], strict=True):
        folder = batch_dir / record["relative_directory"]
        proof_raw = bridge._read_regular(_safe_path(folder / "flux_board_handoff_manifest.json"))
        if bridge._sha(proof_raw) != record["handoff_manifest_sha256"]:
            raise ValueError("FLUX_DRAFT_HANDOFF_CHANGED")
        proof = json.loads(proof_raw, object_pairs_hook=bridge._json_pairs)
        if job["refs"] != [entry["relative_path"] for entry in proof["references"]]:
            raise ValueError("FLUX_DRAFT_REFERENCE_SCOPE_MISMATCH")
        if "draft_guidance" in batch or batch.get("character_pilot") is True:
            # The pinned runner consumes the jobs file, not a caller-edited
            # candidate graph. Both must carry the same reviewed draft text.
            graph_raw = bridge._read_regular(
                _safe_path(folder / "flux_board_candidate_api_graph.json"),
            )
            graph = json.loads(graph_raw, object_pairs_hook=bridge._json_pairs)
            prompt = job.get("prompt")
            if (
                not isinstance(prompt, str)
                or bridge._sha(prompt.encode("utf-8")) != record.get("applied_prompt_sha256")
                or bridge._sha(graph_raw) != record.get("api_graph_sha256")
                or graph.get("4", {}).get("inputs", {}).get("text") != prompt
            ):
                raise ValueError("FLUX_DRAFT_GUIDANCE_PROMPT_MISMATCH")
        if "style_pilot" in batch:
            # 06a. The alternative graph and runner job must agree on the
            #      pinned model and the explicitly chosen pilot strength.
            strength = batch["style_pilot"]["lora_strength"]
            if (
                strength != bridge.STYLE_PILOT_STRENGTHS.get(batch["variant"])
                or proof.get("style_pilot") is not True
                or proof.get("lora_strength") != strength
                or job.get("lora") != {"name": "maotai_lora_v2.safetensors", "strength": strength}
                or graph.get("6", {}).get("inputs", {}).get("strength_model") != strength
                or proof["references"][-1].get("role") != "style_reference"
            ):
                raise ValueError("FLUX_DRAFT_STYLE_PILOT_MISMATCH")
        if batch.get("character_pilot") is True:
            # 06b. A character-only draft has two named references and no
            #      inherited production package, scene, or arbitrary prompt.
            style_first = batch.get("style_first") is True
            if (
                batch.get("schema") != bridge.CHARACTER_BATCH_SCHEMA
                or len(batch["shots"]) != 1
                or proof.get("schema") != bridge.CHARACTER_HANDOFF_SCHEMA
                or proof.get("character_request_sha256") != batch["character_request_sha256"]
                or (proof.get("style_first") is True) != style_first
                or [entry["role"] for entry in proof["references"]] != (
                    ["style_reference"] if style_first else ["character_master", "style_reference"])
                or job.get("prompt") != (bridge.STYLE_FIRST_PROMPT if style_first else bridge.CHARACTER_PROMPT)
                or job.get("seeds") != [bridge.CHARACTER_SEED]
                or (style_first and (
                    "lora" in job
                    or proof.get("character_master_sha256") is not None
                    or proof.get("lora_v2_sha256") is not None
                    or proof["references"][0]["sha256"] != bridge.STYLE_FIRST_REFERENCE_SHA256
                    or any("lora" in str(node.get("class_type", "")).lower() for node in graph.values())
                    or graph.get("24", {}).get("inputs", {}).get("model") != ["1", 0]
                ))
                or (not style_first and (
                    job.get("lora") != {"name": "maotai_lora_v2.safetensors", "strength": bridge.CHARACTER_STRENGTH}
                    or graph.get("6", {}).get("inputs", {}).get("strength_model") != bridge.CHARACTER_STRENGTH
                ))
            ):
                raise ValueError("FLUX_DRAFT_CHARACTER_SCOPE_MISMATCH")
        for entry in proof["references"]:
            relative = entry["relative_path"]
            original = _safe_path(bridge._resolve_ref(runner.parent, relative))
            data = bridge._read_regular(original)
            digest = bridge._sha(data)
            if digest != entry["sha256"] or len(data) != entry["bytes"]:
                raise ValueError("FLUX_DRAFT_REFERENCE_CHANGED")
            basename = ("PTV2_" + original.name).casefold()
            if basename in names and names[basename] != digest:
                raise ValueError("FLUX_DRAFT_REFERENCE_BASENAME_COLLISION")
            names[basename] = digest
            # Historical runner copies by basename. Never overwrite different
            # existing Comfy input bytes; identical content is permitted.
            destination = _safe_path(comfy_input / ("PTV2_" + original.name))
            if destination.exists() and _hash(destination) != digest:
                raise ValueError("FLUX_DRAFT_COMFY_INPUT_COLLISION")
            if relative in staged:
                if staged[relative] != digest:
                    raise ValueError("FLUX_DRAFT_REFERENCE_CHANGED")
                continue
            target = stage / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            _write_new(target, data)
            staged[relative] = digest
    _write_new(stage / "run_flux_board.py", raw)
    _write_new(stage / "flux_board_jobs.json", jobs_raw)
    return batch


def collect_character_batch(batch_dir: Path, output_root: Path, batch: dict) -> dict:
    """Reuse exact embedded-PNG graph checks, never the E01 approval schema."""
    from collect_local_keyframe_outputs import verified_output, _without_exact_load_image_input_hashes
    from comfy_png_embedded_evidence import recover_embedded_png

    # 01. Caller has rebuilt and staged the exact approved preview.
    #     Recheck on-disk graph, handoff, output geometry and embedded bytes.
    record = batch["shots"][0]
    folder = batch_dir / record["relative_directory"]
    graph_raw = bridge._read_regular(_safe_path(folder / "flux_board_candidate_api_graph.json"))
    proof_raw = bridge._read_regular(_safe_path(folder / "flux_board_handoff_manifest.json"))
    if (bridge._sha(graph_raw) != record["api_graph_sha256"]
        or bridge._sha(proof_raw) != record["handoff_manifest_sha256"]):
        raise ValueError("FLUX_DRAFT_CHARACTER_PROOF_CHANGED")
    proof = json.loads(proof_raw, object_pairs_hook=bridge._json_pairs)
    filename = record["runner_output_filename"]
    path, data, dimensions = verified_output(output_root, "", filename)
    embedded, evidence = recover_embedded_png(data, filename)
    refs = {"PTV2_" + Path(item["relative_path"]).name: item["sha256"]
            for item in proof["references"]}
    embedded = _without_exact_load_image_input_hashes(embedded, refs)
    sha = bridge._sha(data)
    if (dimensions != (832, 480) or bridge._sha(embedded) != record["graph_canonical_sha256"]
        or evidence["source_image_sha256"] != sha):
        raise ValueError("FLUX_DRAFT_CHARACTER_EMBEDDED_GRAPH_MISMATCH")
    return {
        "schema": "picotoo.flux-character-master-result.v1",
        **({"style_first": True} if batch.get("style_first") is True else {}),
        "character_request_sha256": batch["character_request_sha256"],
        "batch_manifest_sha256": _hash(batch_dir / "batch_manifest.json"),
        "output_relative_path": (Path(batch["runner_output_directory"]) / path).as_posix(),
        "sha256": sha, "bytes": len(data), "width": 832, "height": 480,
        "graph_canonical_sha256": record["graph_canonical_sha256"],
        "embedded_prompt_graph_verified": True,
        "visual_review": "UNREVIEWED", "owner_approved": False,
        "production_authorized": False, "reference_approved": False,
    }


def execute(args: argparse.Namespace) -> Path:
    if sys.platform != "win32":
        raise ValueError("FLUX_DRAFT_WINDOWS_REQUIRED")
    # 01. An explicit CPU-preview hash is mandatory for pilot execution.
    style_pilot = getattr(args, "style_pilot", False)
    expected_pilot = getattr(args, "pilot_batch_sha256", None)
    character_request = getattr(args, "character_request", None)
    if character_request is not None:
        if (style_pilot or args.package is not None or args.package_sha256 is not None
            or args.reference_map is not None or args.reference_catalog is not None
            or args.shot is not None or args.variant != 0):
            raise ValueError("FLUX_DRAFT_CHARACTER_SCOPE_MISMATCH")
        bridge._validate_sha(expected_pilot)
    elif style_pilot:
        if args.reference_map is None:
            raise ValueError("FLUX_DRAFT_STYLE_PILOT_MAP_REQUIRED")
        bridge._validate_sha(expected_pilot)
    elif expected_pilot is not None:
        raise ValueError("FLUX_DRAFT_STYLE_PILOT_SCOPE_INVALID")
    # 07. Explicit standalone creative draft, only while the existing
    #     acceptance gate is HOLD. Never modify the gate or a Core job.
    local = os.environ.get("LOCALAPPDATA")
    if not local:
        raise ValueError("FLUX_DRAFT_LOCALAPPDATA_REQUIRED")
    journal = _safe_path(Path(local) / "PicotooPetV2" / "MediaWorker" / "v1")
    if not journal.is_dir():
        raise ValueError("FLUX_DRAFT_EXISTING_JOURNAL_REQUIRED")
    marker = journal / "flux-draft-in-progress.json"
    gate = journal / "three-shot-acceptance.json"
    stage = _safe_path(args.run_dir)
    if stage.exists() or not stage.parent.is_dir():
        raise ValueError("FLUX_DRAFT_NEW_RUN_DIRECTORY_REQUIRED")
    # Paths come only from the exact pinned runner bytes (same check as staging).
    runner_raw = bridge._read_regular(_safe_path(args.runner), max_bytes=128_000)
    if bridge._sha(runner_raw) != bridge.RUNNER_SHA256:
        raise ValueError("FLUX_DRAFT_RUNNER_CHANGED")
    comfy_root, python_exe = runner_installation_paths(runner_raw)
    # Validate the LoRA actually visible to the historical Comfy instance,
    # not an unrelated same-named copy supplied by the operator.
    lora = _safe_path(comfy_root / "models" / "loras" / "maotai_lora_v2.safetensors")
    if lora != _safe_path(args.lora) or _hash(lora) != bridge.LORA_V2_SHA256:
        raise ValueError("FLUX_DRAFT_ACTIVE_LORA_MISMATCH")
    if not _safe_path(python_exe).is_file() or not _safe_path(comfy_root / "main.py").is_file():
        raise ValueError("FLUX_DRAFT_LEGACY_INSTALLATION_MISSING")
    comfy_input = _safe_path(comfy_root / "input")
    if not comfy_input.is_dir():
        raise ValueError("FLUX_DRAFT_COMFY_INPUT_MISSING")

    with _windows_handle(journal / "gpu.lock", write=True, create=True, share=0):
        with _windows_handle(gate, write=False, create=False, share=1) as hold:
            if json.loads(hold.read(1025), object_pairs_hook=bridge._json_pairs) != {
                "schema_version": "1.0", "mode": "hold"
            } or not _safe_path(Path(str(gate) + ".armed")).is_file():
                raise ValueError("FLUX_DRAFT_HOLD_REQUIRED")
            if marker.exists():
                raise ValueError("FLUX_DRAFT_RECONCILIATION_REQUIRED")
            with _windows_handle(journal / "journal.lock", write=True, create=True, share=0):
                _require_idle_journal(journal)
            _require_ports_idle()
            stage.mkdir()
            batch_dir = stage / "prepared"
            # 08. Regenerate from the exact frozen ZIP and existing builder.
            #     This is not a generic arbitrary-graph execution endpoint.
            if character_request is not None:
                bridge.prepare_character_batch(
                    request_file=_safe_path(character_request),
                    runner_file=_safe_path(args.runner), lora_file=lora, output_dir=batch_dir,
                )
            else:
                if args.reference_catalog is not None:
                    # 08a. Resolve the exact reusable scene/subject binding.
                    bindings = bridge.resolve_reusable_bindings(
                        _safe_path(args.package), args.package_sha256,
                        _safe_path(args.reference_catalog), args.shot,
                    )
                    binding_file = stage / "resolved-reference-map.json"
                    _write_new(binding_file, json.dumps(bindings, ensure_ascii=False,
                                                         sort_keys=True).encode("utf-8"))
                else:
                    binding_file = _safe_path(args.reference_map)
                bridge.prepare_package_batch(
                    package_file=_safe_path(args.package), package_sha=args.package_sha256,
                    bindings_file=binding_file, runner_file=_safe_path(args.runner),
                    lora_file=lora, output_dir=batch_dir, variant=args.variant, selected_shot=args.shot,
                    style_pilot=style_pilot,
                )
            if (style_pilot or character_request is not None) and _hash(batch_dir / "batch_manifest.json") != expected_pilot:
                raise ValueError("FLUX_DRAFT_STYLE_PILOT_PREVIEW_CHANGED")
            batch = stage_inputs(batch_dir=batch_dir, runner=args.runner, stage=stage,
                                 comfy_input=comfy_input)
            # 09. Durable marker before starting any GPU process. On timeout,
            #     crash, incomplete output or uncertain cleanup it remains HOLD.
            _write_new(marker, json.dumps({
                "schema": "picotoo.flux-draft-in-progress.v1",
                "batch_sha256": _hash(batch_dir / "batch_manifest.json"),
                **({"character_request_sha256": batch["character_request_sha256"]}
                   if character_request is not None else {
                       "creative_package_sha256": args.package_sha256, "variant": args.variant,
                   }),
            }, sort_keys=True).encode())
            # Keep the original verified runner and its fixed private Comfy
            # startup. It receives only the newly staged, hash-bound jobs file.
            # No shell, no API keys, no model update.
            with (stage / "execution.log").open("xb") as log:
                result = subprocess.run([str(python_exe), "-B", str(stage / "run_flux_board.py"),
                                         "flux_board_jobs.json"],
                                        cwd=stage, stdin=subprocess.DEVNULL, stdout=log,
                                        stderr=subprocess.STDOUT, check=False, timeout=2400)
            if result.returncode != 0:
                raise ValueError("FLUX_DRAFT_RUNNER_FAILED")
            _require_ports_idle()
            # 10. The legacy runner can exit zero after a failed individual
            #     shot; exact embedded-graph collection must pass ALL shots.
            out = stage / batch["runner_output_directory"]
            if character_request is not None:
                receipt = collect_character_batch(batch_dir, _safe_path(out), batch)
                report = stage / "character-master-result.json"
                _write_new(report, json.dumps(receipt, ensure_ascii=False, sort_keys=True).encode())
                marker.unlink()
                return report
            candidates = collect_flux_batch(batch_dir, None, _safe_path(out))
            # Keep a common root across multiple variants: select run_dir.parent
            # once in the existing desktop candidate preview.
            prefix = (Path(stage.name) / out.name).as_posix()
            for shot in candidates["shots"]:
                for candidate in shot["candidates"]:
                    candidate["output_relative_path"] = prefix + "/" + candidate["output_relative_path"]
            # 10a. Experimental pixels must never appear in the existing
            #      frozen E01 candidate-approval entry automatically.
            report = stage / ("style-pilot-result.json" if style_pilot else "keyframe-candidates.json")
            _write_new(report, json.dumps(candidates, ensure_ascii=False, sort_keys=True).encode())
            marker.unlink()
            return report


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--package", type=Path)
    source.add_argument("--character-request", type=Path)
    parser.add_argument("--package-sha256")
    bindings = parser.add_mutually_exclusive_group()
    bindings.add_argument("--reference-map", type=Path)
    bindings.add_argument("--reference-catalog", type=Path)
    parser.add_argument("--runner", type=Path, required=True)
    parser.add_argument("--lora", type=Path, required=True)
    parser.add_argument("--run-dir", type=Path, required=True)
    parser.add_argument("--variant", type=int, default=0)
    parser.add_argument("--shot")
    parser.add_argument("--style-pilot", action="store_true")
    parser.add_argument("--pilot-batch-sha256")
    parser.add_argument("--execute", action="store_true", help="explicit local GPU draft consent")
    args = parser.parse_args()
    if args.package is not None and (
        args.package_sha256 is None or (args.reference_map is None and args.reference_catalog is None)
    ):
        parser.error("--package requires --package-sha256 and one reference binding")
    if not args.execute:
        parser.error("--execute is required; use prepare_existing_flux_board_shot.py for CPU-only preparation")
    report = execute(args)
    print("FLUX_DRAFT_CANDIDATES_READY=" + str(report))
    print("PRODUCTION_AUTHORIZED=FALSE; OWNER_APPROVED=FALSE; VISUAL_REVIEW=REQUIRED")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
