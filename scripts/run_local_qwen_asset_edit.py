#!/usr/bin/env python3
"""One local Qwen asset-edit draft using the exact historical C8B graph template.

The old archive supplies a verified graph and model identities, NOT authority.
The new request and preview hash are independent. No Core production job,
arbitrary graph execution, model download, or automatic candidate approval.
"""
from __future__ import annotations

import argparse
from contextlib import ExitStack
import hashlib
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import urllib.request
import zipfile

# 01. Reuse the installed FLUX draft's Windows resource gates and PNG evidence.
from run_existing_flux_board_batch import (
    _safe_path, _hash, _write_new, _windows_handle, _require_idle_journal,
    _require_ports_idle, runner_installation_paths,
)
import prepare_existing_flux_board_shot as bridge
from collect_local_keyframe_outputs import (
    candidate_history, verified_output, png_chunks_checked,
    _without_exact_load_image_input_hashes,
)
from comfy_png_embedded_evidence import recover_embedded_png
from recover_comfy_keyframe_workflow import (
    NoRedirect, canonical_bytes, parse_history, prompt_identity, MAX_HISTORY_BYTES,
)

TEMPLATE_SHA256 = "4e16064f4586387208cf59ca36bab29cf858da5dae369f5a0c3363529c01420e"
TEMPLATE_TASK = "A_27183"
REQUEST_SCHEMA = "picotoo.local-qwen-asset-edit-request.v1"
PREVIEW_SCHEMA = "picotoo.local-qwen-asset-edit-preview.v1"
MAX_ZIP = 64 * 1024 * 1024
MAX_PNG = 32 * 1024 * 1024
MAX_GRAPH = 256_000
ORIGIN = "http://127.0.0.1:8190"
MODEL_SLOTS = {
    "UNETLoader": ("diffusion_models", "unet_name"),
    "CLIPLoader": ("text_encoders", "clip_name"),
    "VAELoader": ("vae", "vae_name"),
    "LoraLoaderModelOnly": ("loras", "lora_name"),
}
ALLOWED = frozenset(MODEL_SLOTS) | frozenset({
    "ModelSamplingAuraFlow", "CFGNorm", "LoadImage", "ImageScaleToTotalPixels",
    "TextEncodeQwenImageEditPlus", "FluxKontextMultiReferenceLatentMethod",
    "VAEEncode", "KSampler", "VAEDecode", "SaveImage",
})


def _sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _basename(value: str) -> str:
    name = value.replace("\\", "/").split("/")[-1]
    if not bridge.FILENAME_PATTERN.fullmatch(name):
        raise ValueError("QWEN_EDIT_MODEL_NAME_INVALID")
    return name


def _read(path: Path, limit: int) -> bytes:
    return bridge._read_regular(_safe_path(path), max_bytes=limit)


def _ancestors(graph: dict, link: object) -> set[str]:
    # 02. Resolve the actual positive/negative wiring, not assumed node IDs.
    pending = [link]
    seen = set()
    while pending:
        value = pending.pop()
        if not (isinstance(value, list) and len(value) == 2
                and isinstance(value[0], str) and type(value[1]) is int):
            continue
        node = value[0]
        if node not in graph:
            raise ValueError("QWEN_EDIT_GRAPH_LINK_INVALID")
        if node not in seen:
            seen.add(node)
            pending.extend(graph[node]["inputs"].values())
    return seen


def _template(path: Path) -> tuple[dict, list[dict], str]:
    # 03. The exact previously executed single-image experiment is the only
    #     admitted template. Read members in memory; never extract the ZIP.
    raw = _read(path, MAX_ZIP)
    if _sha(raw) != TEMPLATE_SHA256:
        raise ValueError("QWEN_EDIT_TEMPLATE_SHA_MISMATCH")
    with zipfile.ZipFile(io.BytesIO(raw)) as archive:
        entries = archive.infolist()
        if (not 1 <= len(entries) <= 64
            or sum(x.file_size for x in entries) > MAX_ZIP
            or len({x.filename.casefold() for x in entries}) != len(entries)):
            raise ValueError("QWEN_EDIT_TEMPLATE_SIZE_INVALID")
        task = parse_history(archive.read("tasks/" + TEMPLATE_TASK + ".json"))
        graph_raw = archive.read("workflows/" + TEMPLATE_TASK + ".json")
        if (task.get("task_id") != TEMPLATE_TASK
            or len(graph_raw) > MAX_GRAPH
            or _sha(graph_raw) != task.get("workflow_sha256")):
            raise ValueError("QWEN_EDIT_TEMPLATE_GRAPH_MISMATCH")
        graph = parse_history(graph_raw)
        model_rows = json.loads(archive.read("MODEL_IDENTITIES.json"),
                                object_pairs_hook=bridge._json_pairs)
    if not isinstance(model_rows, list) or not 1 <= len(model_rows) <= 8:
        raise ValueError("QWEN_EDIT_TEMPLATE_MODELS_INVALID")
    model_hashes = {}
    for item in model_rows:
        name = _basename(item["path"])
        digest = bridge._validate_sha(item["sha256"])
        if name in model_hashes:
            raise ValueError("QWEN_EDIT_TEMPLATE_MODELS_INVALID")
        model_hashes[name] = digest

    if not 1 <= len(graph) <= 64:
        raise ValueError("QWEN_EDIT_GRAPH_SIZE_INVALID")
    models = []
    for node in graph.values():
        if not isinstance(node, dict) or node.get("class_type") not in ALLOWED:
            raise ValueError("QWEN_EDIT_NODE_NOT_ALLOWED")
        if not isinstance(node.get("inputs"), dict):
            raise ValueError("QWEN_EDIT_NODE_INVALID")
        kind = node["class_type"]
        if kind in MODEL_SLOTS:
            category, field = MODEL_SLOTS[kind]
            name = node["inputs"][field]
            if name != _basename(name) or name not in model_hashes:
                raise ValueError("QWEN_EDIT_MODEL_BINDING_INVALID")
            models.append({"category": category, "name": name, "sha256": model_hashes[name]})
    if ({m["name"] for m in models} != set(model_hashes)
        or len(models) != len(model_hashes)):
        raise ValueError("QWEN_EDIT_MODEL_BINDING_INVALID")
    models.sort(key=lambda m: (m["category"], m["name"]))
    return graph, models, _sha(graph_raw)


def build_preview(*, template: Path, request: Path, asset: Path) -> tuple[dict, dict, bytes]:
    """CPU-only preparation. The model bytes are pinned at execution."""
    request_raw = _read(request, 32_000)
    spec = parse_history(request_raw)
    if (set(spec) != {"schema", "style_profile", "asset_role", "asset_sha256", "prompt", "seed"}
        or spec["schema"] != REQUEST_SCHEMA
        or not isinstance(spec["style_profile"], str)
        or not re.fullmatch(r"[A-Z][A-Z0-9_]{1,47}", spec["style_profile"])
        or spec["asset_role"] not in ("character", "scene", "prop")
        or not isinstance(spec["prompt"], str) or not 10 <= len(spec["prompt"].strip()) <= 4000
        or type(spec["seed"]) is not int or not 0 <= spec["seed"] < 2**63):
        raise ValueError("QWEN_EDIT_REQUEST_INVALID")
    asset_sha = bridge._validate_sha(spec["asset_sha256"])
    image = _read(asset, MAX_PNG)
    if _sha(image) != asset_sha:
        raise ValueError("QWEN_EDIT_ASSET_SHA_MISMATCH")
    width, height = png_chunks_checked(image)
    if width * height > 8_000_000:
        raise ValueError("QWEN_EDIT_ASSET_TOO_LARGE")
    graph, models, template_graph_sha = _template(template)

    # 04. Exactly one input, one sampler and one output; preserve every
    #     model selector, sampler setting and non-editable graph connection.
    def nodes(kind: str) -> list[str]:
        return [key for key, node in graph.items() if node["class_type"] == kind]

    inputs, samplers, outputs = (nodes(k) for k in ("LoadImage", "KSampler", "SaveImage"))
    encoders = set(nodes("TextEncodeQwenImageEditPlus"))
    if len(inputs) != 1 or len(samplers) != 1 or len(outputs) != 1 or len(encoders) != 2:
        raise ValueError("QWEN_EDIT_TEMPLATE_NOT_SINGLE_IMAGE")
    sampler = graph[samplers[0]]["inputs"]
    if (sampler.get("steps") != 4 or sampler.get("cfg") != 1.0
        or sampler.get("denoise") != 1.0 or sampler.get("sampler_name") != "euler"
        or sampler.get("scheduler") != "simple"):
        raise ValueError("QWEN_EDIT_TEMPLATE_SAMPLER_INVALID")
    positive_tree = _ancestors(graph, sampler.get("positive"))
    negative_tree = _ancestors(graph, sampler.get("negative"))
    positive = encoders & positive_tree
    negative = encoders & negative_tree
    if (len(positive) != 1 or len(negative) != 1 or not positive.isdisjoint(negative)
        or inputs[0] not in positive_tree):
        raise ValueError("QWEN_EDIT_TEMPLATE_PROMPT_WIRING_INVALID")
    # 05. New draft identity incorporates exact source, request and template.
    #     No original research task/approval ID is used for execution.
    identity = _sha(canonical_bytes({"request": _sha(request_raw), "template": TEMPLATE_SHA256}))
    input_name = "PTV2_AE_" + asset_sha[:32] + ".png"
    subfolder = "PicotooPet_AssetEdit/" + identity[:32]
    graph[inputs[0]]["inputs"]["image"] = input_name
    graph[next(iter(positive))]["inputs"]["prompt"] = spec["prompt"].strip()
    graph[next(iter(negative))]["inputs"]["prompt"] = ""
    sampler["seed"] = spec["seed"]
    graph[outputs[0]]["inputs"]["filename_prefix"] = subfolder + "/candidate"
    # Frozen research graphs are API graphs, not history with runtime cache
    # annotations. Do not silently discard unrelated metadata or nodes.
    if any("is_changed" in node for node in graph.values()):
        raise ValueError("QWEN_EDIT_TEMPLATE_RUNTIME_GRAPH_DENIED")
    preview = {
        "schema": PREVIEW_SCHEMA,
        "request_sha256": _sha(request_raw),
        "template_sha256": TEMPLATE_SHA256,
        "template_graph_sha256": template_graph_sha,
        "graph_sha256": _sha(canonical_bytes(graph)),
        "style_profile": spec["style_profile"], "asset_role": spec["asset_role"],
        "source_sha256": asset_sha, "source_dimensions": [width, height],
        "input_name": input_name, "output_subfolder": subfolder,
        "save_node": outputs[0], "seed": spec["seed"], "models": models,
        "model_bytes_verified": False, "production_authorized": False,
        "reference_approved": False, "gpu_post": 0,
    }
    return preview, graph, image


def prepare(*, template: Path, request: Path, asset: Path, output: Path) -> str:
    # 06. Publish a complete CPU preview atomically, without touching Comfy.
    target = _safe_path(output)
    if target.exists() or not target.parent.is_dir():
        raise ValueError("QWEN_EDIT_FRESH_DIRECTORY_REQUIRED")
    preview, graph, _image = build_preview(template=template, request=request, asset=asset)
    raw = canonical_bytes(preview)
    with tempfile.TemporaryDirectory(prefix=".asset-edit-", dir=target.parent) as temp:
        staged = Path(temp) / "preview"
        staged.mkdir()
        _write_new(staged / "preview.json", raw)
        _write_new(staged / "graph.json", canonical_bytes(graph))
        staged.rename(target)
    return _sha(raw)


def _api(path: str, payload: dict | None = None) -> dict:
    # 07. Only the private loopback server. No redirects, proxy or external API.
    if path not in ("/system_stats", "/queue", "/prompt") and not re.fullmatch(
            r"/history/[0-9a-f-]{36}", path):
        raise ValueError("QWEN_EDIT_ENDPOINT_INVALID")
    if (payload is not None) != (path == "/prompt"):
        raise ValueError("QWEN_EDIT_METHOD_INVALID")
    request = urllib.request.Request(
        ORIGIN + path, data=canonical_bytes(payload) if payload is not None else None,
        headers={"Content-Type": "application/json", "Accept": "application/json"},
        method="POST" if payload is not None else "GET",
    )
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())
    with opener.open(request, timeout=30 if payload is not None else 5) as response:
        return parse_history(response.read(MAX_HISTORY_BYTES + 1))


def _queue_empty() -> None:
    queue = _api("/queue")
    if queue.get("queue_running") != [] or queue.get("queue_pending") != []:
        raise ValueError("QWEN_EDIT_QUEUE_BUSY")


def collect(preview: dict, history: dict, pid: str, output_root: Path) -> tuple[dict, bytes]:
    # 08. Require exact completed history AND exact embedded PNG graph.
    #     Comfy LoadImage cache markers may only equal the staged image hash.
    entry = history.get(pid)
    if not isinstance(entry, dict) or not isinstance(entry.get("prompt"), list) or len(entry["prompt"]) < 3:
        raise ValueError("QWEN_EDIT_HISTORY_MISSING")
    refs = {preview["input_name"]: preview["source_sha256"]}
    normalized = _without_exact_load_image_input_hashes(canonical_bytes(entry["prompt"][2]), refs)
    clean = {**entry, "prompt": [*entry["prompt"]]}
    clean["prompt"][2] = parse_history(normalized)
    outputs = candidate_history({pid: clean}, pid, preview["graph_sha256"])
    if len(outputs) != 1:
        raise ValueError("QWEN_EDIT_OUTPUT_COUNT_INVALID")
    item = outputs[0]
    # 08a. Windows Comfy returns backslashes; normalize separators only.
    #      Exact expected scope and the existing safe path checks still apply.
    subfolder = item["subfolder"].replace("\\", "/")
    if (item["node_id"] != preview["save_node"]
        or subfolder != preview["output_subfolder"]
        or not re.fullmatch(r"candidate_[0-9]+_\.png", item["filename"])):
        raise ValueError("QWEN_EDIT_OUTPUT_SCOPE_MISMATCH")
    _safe_path(output_root / subfolder / item["filename"])
    _path, pixels, dimensions = verified_output(output_root, subfolder, item["filename"])
    embedded, evidence = recover_embedded_png(pixels, item["filename"])
    digest = _sha(pixels)
    if (_sha(_without_exact_load_image_input_hashes(embedded, refs)) != preview["graph_sha256"]
        or evidence["source_image_sha256"] != digest):
        raise ValueError("QWEN_EDIT_OUTPUT_GRAPH_MISMATCH")
    receipt = {
        "schema": "picotoo.local-qwen-asset-edit-result.v1",
        "preview_sha256": _sha(canonical_bytes(preview)), "prompt_id": pid,
        "style_profile": preview["style_profile"], "asset_role": preview["asset_role"],
        "source_sha256": preview["source_sha256"], "graph_sha256": preview["graph_sha256"],
        "output": "candidate.png", "output_sha256": digest,
        "dimensions": list(dimensions), "bytes": len(pixels),
        "model_bytes_verified": True, "embedded_graph_verified": True,
        "history_verified": True, "visual_review": "UNREVIEWED",
        "reference_approved": False, "production_authorized": False, "gpu_post": 1,
    }
    return receipt, pixels


def execute(*, template: Path, request: Path, asset: Path, runner: Path,
            output: Path, expected_preview: str) -> Path:
    if sys.platform != "win32":
        raise ValueError("QWEN_EDIT_WINDOWS_REQUIRED")
    bridge._validate_sha(expected_preview)
    preview, graph, image = build_preview(template=template, request=request, asset=asset)
    if _sha(canonical_bytes(preview)) != expected_preview:
        raise ValueError("QWEN_EDIT_PREVIEW_CHANGED")
    local = os.environ.get("LOCALAPPDATA")
    if not local:
        raise ValueError("QWEN_EDIT_JOURNAL_REQUIRED")
    journal = _safe_path(Path(local) / "PicotooPetV2" / "MediaWorker" / "v1")
    if not journal.is_dir():
        raise ValueError("QWEN_EDIT_JOURNAL_REQUIRED")
    target = _safe_path(output)
    if target.exists() or not target.parent.is_dir():
        raise ValueError("QWEN_EDIT_FRESH_DIRECTORY_REQUIRED")
    runner_raw = _read(runner, 128_000)
    if runner.name != "run_flux_board.py" or _sha(runner_raw) != bridge.RUNNER_SHA256:
        raise ValueError("QWEN_EDIT_INSTALLATION_SOURCE_MISMATCH")
    comfy, python = map(_safe_path, runner_installation_paths(runner_raw))
    if not python.is_file() or not _safe_path(comfy / "main.py").is_file():
        raise ValueError("QWEN_EDIT_INSTALLATION_MISSING")
    input_root, output_root = (_safe_path(comfy / name) for name in ("input", "output"))
    if not input_root.is_dir() or not output_root.is_dir():
        raise ValueError("QWEN_EDIT_INSTALLATION_MISSING")
    gate = journal / "three-shot-acceptance.json"
    # 09. Use the same durable uncertainty marker checked by existing draft
    #     paths. HOLD is not a signed production or old research authorization.
    marker = journal / "flux-draft-in-progress.json"
    with ExitStack() as stack:
        stack.enter_context(_windows_handle(journal / "gpu.lock", write=True, create=True, share=0))
        hold = stack.enter_context(_windows_handle(gate, write=False, create=False, share=1))
        if (parse_history(hold.read(1025)) != {"schema_version": "1.0", "mode": "hold"}
            or not _safe_path(Path(str(gate) + ".armed")).is_file()):
            raise ValueError("QWEN_EDIT_HOLD_REQUIRED")
        if marker.exists():
            raise ValueError("QWEN_EDIT_RECONCILIATION_REQUIRED")
        with _windows_handle(journal / "journal.lock", write=True, create=True, share=0):
            _require_idle_journal(journal)
        _require_ports_idle()
        if _safe_path(output_root / preview["output_subfolder"]).exists():
            raise ValueError("QWEN_EDIT_OUTPUT_ALREADY_EXISTS")
        # 10. Pin model files read-only across execution; hash once per
        #     actual run, streaming rather than loading gigabytes into RAM.
        for model in preview["models"]:
            path = _safe_path(comfy / "models" / model["category"] / model["name"])
            handle = stack.enter_context(_windows_handle(path, write=False, create=False, share=1))
            digest = hashlib.file_digest(handle, "sha256").hexdigest()
            if digest != model["sha256"]:
                raise ValueError("QWEN_EDIT_MODEL_SHA_MISMATCH")
        vram = subprocess.run(
            ["nvidia-smi", "--query-gpu=memory.used,memory.total", "--format=csv,noheader,nounits"],
            capture_output=True, text=True, check=True, timeout=15,
        ).stdout.strip()
        used, _total = (int(x.strip()) for x in vram.split(","))
        if used > 5000:
            raise ValueError("QWEN_EDIT_GPU_BUSY")
        destination = _safe_path(input_root / preview["input_name"])
        if not destination.exists():
            _write_new(destination, image)
        pinned = stack.enter_context(_windows_handle(destination, write=False, create=False, share=1))
        if hashlib.file_digest(pinned, "sha256").hexdigest() != preview["source_sha256"]:
            raise ValueError("QWEN_EDIT_INPUT_COLLISION")
        target.mkdir()
        _write_new(target / "preview.json", canonical_bytes(preview))
        _write_new(target / "graph.json", canonical_bytes(graph))
        _write_new(marker, canonical_bytes({
            "schema": "picotoo.flux-draft-in-progress.v1",
            "batch_sha256": expected_preview, "asset_edit_request_sha256": preview["request_sha256"],
        }))
        # 11. Same private Comfy installation and startup flags as the
        #     verified legacy runner. One POST; never retry uncertain admission.
        env = dict(os.environ, PYTHONPATH=str(comfy / ".venv" / "Lib" / "site-packages"))
        with (target / "comfyui_server.log").open("xb") as log:
            process = subprocess.Popen(
                [str(python), "main.py", "--listen", "127.0.0.1", "--port", "8190",
                 "--disable-auto-launch", "--disable-api-nodes"],
                cwd=comfy, env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
            )
            try:
                for _ in range(120):
                    if process.poll() is not None:
                        raise ValueError("QWEN_EDIT_COMFY_EXITED")
                    try:
                        _api("/system_stats")
                        break
                    except OSError:
                        time.sleep(1)
                else:
                    raise ValueError("QWEN_EDIT_COMFY_START_TIMEOUT")
                _queue_empty()
                _write_new(target / "submission-intent.json", canonical_bytes({"preview_sha256": expected_preview}))
                submitted = _api("/prompt", {"prompt": graph})
                pid = prompt_identity(submitted["prompt_id"])
                _write_new(target / "submission-receipt.json", canonical_bytes({"prompt_id": pid}))
                deadline = time.monotonic() + 600
                while True:
                    history = _api("/history/" + pid)
                    if pid in history:
                        break
                    if process.poll() is not None or time.monotonic() >= deadline:
                        raise ValueError("QWEN_EDIT_RESULT_UNCERTAIN")
                    time.sleep(1)
                # 11a. Preserve exact history BEFORE collection, even if
                #      a platform-specific output check rejects the result.
                _write_new(target / "history.json", canonical_bytes(history))
                receipt, pixels = collect(preview, history, pid, output_root)
                _queue_empty()
                _write_new(target / "candidate.png", pixels)
                _write_new(target / "asset-edit-result.json", canonical_bytes(receipt))
            finally:
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=20)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait(timeout=20)
        # 12. Failed/uncertain executions deliberately retain the marker.
        _require_ports_idle()
        marker.unlink()
    return target / "asset-edit-result.json"


def recover_existing(*, template: Path, request: Path, asset: Path, runner: Path,
                     run_dir: Path, expected_preview: str, expected_png: str) -> Path:
    """Offline reconciliation, never a new GPU submission or production grant.

    The original failed collector did not persist history before validating.
    A recovered PNG is not retroactively certified as successful history.
    """
    if sys.platform != "win32":
        raise ValueError("QWEN_EDIT_WINDOWS_REQUIRED")
    bridge._validate_sha(expected_preview)
    bridge._validate_sha(expected_png)
    preview, graph, _source = build_preview(template=template, request=request, asset=asset)
    if _sha(canonical_bytes(preview)) != expected_preview:
        raise ValueError("QWEN_EDIT_PREVIEW_CHANGED")
    local = os.environ.get("LOCALAPPDATA")
    if not local:
        raise ValueError("QWEN_EDIT_JOURNAL_REQUIRED")
    journal = _safe_path(Path(local) / "PicotooPetV2" / "MediaWorker" / "v1")
    target = _safe_path(run_dir)
    runner_raw = _read(runner, 128_000)
    if runner.name != "run_flux_board.py" or _sha(runner_raw) != bridge.RUNNER_SHA256:
        raise ValueError("QWEN_EDIT_INSTALLATION_SOURCE_MISMATCH")
    comfy, _python = map(_safe_path, runner_installation_paths(runner_raw))
    output_root = _safe_path(comfy / "output")
    marker = journal / "flux-draft-in-progress.json"
    gate = journal / "three-shot-acceptance.json"
    # 13. Reuse both locks. Exact marker, intent, prompt ID, preview and graph
    #     must all belong to this failed edit, not another draft or job.
    with ExitStack() as stack:
        stack.enter_context(_windows_handle(journal / "gpu.lock", write=True, create=True, share=0))
        hold = stack.enter_context(_windows_handle(gate, write=False, create=False, share=1))
        if (parse_history(hold.read(1025)) != {"schema_version": "1.0", "mode": "hold"}
            or not _safe_path(Path(str(gate) + ".armed")).is_file()):
            raise ValueError("QWEN_EDIT_HOLD_REQUIRED")
        stack.enter_context(_windows_handle(journal / "journal.lock", write=True, create=True, share=0))
        _require_idle_journal(journal)
        _require_ports_idle()
        marker_raw = _read(marker, 32_000)
        if parse_history(marker_raw) != {
            "schema": "picotoo.flux-draft-in-progress.v1",
            "batch_sha256": expected_preview, "asset_edit_request_sha256": preview["request_sha256"],
        }:
            raise ValueError("QWEN_EDIT_RECOVERY_MARKER_MISMATCH")
        if (_read(target / "preview.json", MAX_GRAPH) != canonical_bytes(preview)
            or _read(target / "graph.json", MAX_GRAPH) != canonical_bytes(graph)
            or parse_history(_read(target / "submission-intent.json", 32_000))
                != {"preview_sha256": expected_preview}):
            raise ValueError("QWEN_EDIT_RECOVERY_SCOPE_MISMATCH")
        submission = parse_history(_read(target / "submission-receipt.json", 32_000))
        if set(submission) != {"prompt_id"}:
            raise ValueError("QWEN_EDIT_RECOVERY_SUBMISSION_INVALID")
        pid = prompt_identity(submission["prompt_id"])
        # 14. Only the exact unique output folder and original PNG are
        #     accepted. No search by recency or copying a Drive thumbnail.
        folder = _safe_path(output_root / preview["output_subfolder"])
        entries = list(folder.iterdir())
        if len(entries) != 1 or not re.fullmatch(r"candidate_[0-9]+_\.png", entries[0].name):
            raise ValueError("QWEN_EDIT_RECOVERY_OUTPUT_COUNT_INVALID")
        name = entries[0].name
        _safe_path(entries[0])
        _path, pixels, dimensions = verified_output(output_root, preview["output_subfolder"], name)
        embedded, evidence = recover_embedded_png(pixels, name)
        if (_sha(pixels) != expected_png or evidence["source_image_sha256"] != expected_png
            or _sha(_without_exact_load_image_input_hashes(
                embedded, {preview["input_name"]: preview["source_sha256"]})) != preview["graph_sha256"]):
            raise ValueError("QWEN_EDIT_RECOVERY_PNG_MISMATCH")
        # 15. If history was actually persisted, validate it. Otherwise
        #     retain the narrower embedded-PNG-only evidence classification.
        history_path = target / "history.json"
        history_verified = history_path.exists()
        if history_verified:
            history_receipt, history_pixels = collect(
                preview, parse_history(_read(history_path, MAX_HISTORY_BYTES)), pid, output_root)
            if history_pixels != pixels or not history_receipt["history_verified"]:
                raise ValueError("QWEN_EDIT_RECOVERY_HISTORY_MISMATCH")
        receipt = {
            "schema": "picotoo.local-qwen-asset-edit-recovery.v1",
            "preview_sha256": expected_preview, "prompt_id": pid,
            "source_sha256": preview["source_sha256"], "graph_sha256": preview["graph_sha256"],
            "output_sha256": expected_png, "dimensions": list(dimensions), "bytes": len(pixels),
            "embedded_graph_verified": True, "history_verified": history_verified,
            "model_bytes_reverified": False, "marker_sha256": _sha(marker_raw),
            "visual_review": "UNREVIEWED", "reference_approved": False,
            "production_authorized": False, "new_gpu_post": 0,
        }
        # 16. Create-only recovery evidence, including a byte-identical
        #     archived marker; allow only identical files on recovery resume.
        #     Copy + verify works even when journal and run are on different drives.
        for path, raw in (
            (target / "recovered-candidate.png", pixels),
            (target / "asset-edit-recovery.json", canonical_bytes(receipt)),
            (target / "flux-draft-in-progress.archived.json", marker_raw),
        ):
            if path.exists():
                if _read(path, MAX_PNG) != raw:
                    raise ValueError("QWEN_EDIT_RECOVERY_EXISTING_FILE_CHANGED")
            else:
                _write_new(path, raw)
        _require_ports_idle()
        if _read(marker, 32_000) != marker_raw:
            raise ValueError("QWEN_EDIT_RECOVERY_MARKER_CHANGED")
        marker.unlink()
    return target / "asset-edit-recovery.json"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--template-zip", type=Path, required=True)
    parser.add_argument("--request", type=Path, required=True)
    parser.add_argument("--asset", type=Path, required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    parser.add_argument("--runner", type=Path)
    parser.add_argument("--preview-sha256")
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--execute", action="store_true")
    modes.add_argument("--recover-existing", action="store_true")
    parser.add_argument("--expected-png-sha256")
    args = parser.parse_args()
    common = dict(template=args.template_zip, request=args.request, asset=args.asset, output=args.output_dir)
    if args.recover_existing:
        if args.runner is None or args.preview_sha256 is None or args.expected_png_sha256 is None:
            parser.error("recovery requires exact preview and PNG hashes, runner and existing run directory")
        result = recover_existing(template=args.template_zip, request=args.request, asset=args.asset,
                                  runner=args.runner, run_dir=args.output_dir,
                                  expected_preview=args.preview_sha256, expected_png=args.expected_png_sha256)
        print("QWEN_ASSET_EDIT_RECOVERY=" + str(result))
        print("NEW_GPU_POST=0")
    elif args.execute:
        if args.expected_png_sha256 is not None:
            parser.error("PNG hash is recovery-only")
        if args.runner is None or args.preview_sha256 is None:
            parser.error("execute requires --runner and --preview-sha256 after separate Owner consent")
        result = execute(**common, runner=args.runner, expected_preview=args.preview_sha256)
        print("QWEN_ASSET_EDIT_RESULT=" + str(result))
    else:
        if args.runner is not None or args.preview_sha256 is not None or args.expected_png_sha256 is not None:
            parser.error("runner and hashes are execution/recovery-only")
        print("QWEN_ASSET_EDIT_PREVIEW_SHA256=" + prepare(**common))
        print("GPU_POST=0; PRODUCTION_AUTHORIZED=FALSE")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
