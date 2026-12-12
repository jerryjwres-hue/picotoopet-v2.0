#!/usr/bin/env python3
"""Prepare one independent B waiting-story FLUX draft bundle, CPU only.

Reuse only the SHA-pinned renderer's build() function. Never call main(),
launch ComfyUI, request approval, or submit a GPU prompt.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import types
import zipfile
from pathlib import Path

import prepare_existing_flux_board_shot as bridge
from run_existing_flux_board_batch import _safe_path, _write_new, runner_installation_paths

ROLE_ORDER = ("character", "scene", "style")
MODEL_SELECTORS = {
    "UNETLoader": ("diffusion_models", "unet_name"),
    "CLIPLoader": ("text_encoders", "clip_name"),
    "VAELoader": ("vae", "vae_name"),
}
SHA = re.compile(r"[0-9a-f]{64}\Z")
NAME = re.compile(r"[A-Za-z0-9_.-]{1,120}\Z")


def canonical(value) -> bytes:
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")


def digest(value: bytes) -> str:
    return hashlib.sha256(value).hexdigest()


def _fail() -> ValueError:
    return ValueError("WAITING_DRAFT_FROZEN_INPUT_MISMATCH")


def _scope(round_preview: dict) -> tuple[dict, list[dict]]:
    # 01. Treat the downloaded Core response as input, never as permission.
    scope = round_preview["scope"]
    scope_digest = scope["scope_digest"]
    if (not isinstance(scope_digest, str) or not SHA.fullmatch(scope_digest)
        or scope_digest != digest(canonical({k: v for k, v in scope.items() if k != "scope_digest"}))
        or scope["schema_version"] != "waiting.keyframe.draft.scope.v1"
        or scope["policy"] != "dynamic-pet-waiting-v1.0.0"
        or (scope["width"], scope["height"]) != (864, 1536)
        or any(scope[key] is not False for key in (
            "auto_retry", "execution_authorized", "reference_approved",
            "render_authorized", "gpu_post_authorized",
        ))
        or [asset["role"] for asset in scope["assets"]] != list(ROLE_ORDER)
        or len(scope["shots"]) != 3 or len({shot["shot_id"] for shot in scope["shots"]}) != 3
        or [shot["order"] for shot in scope["shots"]] != [1, 2, 3]
        or len({shot["camera_framing"] for shot in scope["shots"]}) != 1
        or not scope["bowl_anchor"].startswith("fixed bowl position: ")
        or round_preview["gpu_post_authorized"] is not False):
        raise _fail()
    assets = []
    for item in scope["assets"]:
        role = item["role"]
        expected = scope["source"]["assets"][role]
        extension = {"image/png": ".png", "image/jpeg": ".jpg", "image/webp": ".webp"}.get(item["media_type"])
        text_style = role == "style" and item["media_type"] == "text/plain"
        if ((extension is None and not text_style) or item["artifact_id"] != expected["artifact_id"]
            or item["sha256"] != expected["sha256"] or not SHA.fullmatch(item["sha256"])
            or type(item["bytes"]) is not int or not 0 < item["bytes"] <= 32 * 1024 * 1024):
            raise _fail()
        if text_style:
            lock = scope.get("style_lock_text")
            if not isinstance(lock, str) or not lock.strip():
                raise _fail()
            raw = lock.encode("utf-8")
            if len(raw) > 16 * 1024 or len(raw) != item["bytes"] or digest(raw) != item["sha256"]:
                raise _fail()
            continue
        if role == "style" and "style_lock_text" in scope:
            raise _fail()
        assets.append({"name": role + extension, "sha256": item["sha256"], "bytes": item["bytes"]})
    if sum(item["bytes"] for item in assets) > 60 * 1024 * 1024:
        raise _fail()
    # 01a. All three sealed frames stay in scope; only an exact explicit
    #      selection may narrow the independently reconstructed task list.
    selection = scope["source"].get("selection")
    if "selection" in scope["source"]:
        if (not isinstance(selection, dict)
            or set(selection) != {"shot_id", "order", "candidate_id"}
            or type(selection["order"]) is not int
            or not isinstance(selection["candidate_id"], str)
            or not re.fullmatch(r"[0-9a-f]{32}", selection["candidate_id"])
            or not any(shot["shot_id"] == selection["shot_id"]
                       and shot["order"] == selection["order"] for shot in scope["shots"])):
            raise _fail()
    tasks = []
    for shot in scope["shots"]:
        shot_id = shot["shot_id"]
        if (not NAME.fullmatch(shot_id) or shot_id in {".", ".."}
            or shot["candidate_count"] != 1 or shot["approval_status"] != "PENDING_HUMAN_REVIEW"
            or digest(shot["still_prompt"].encode("utf-8")) != shot["prompt_sha256"]):
            raise _fail()
        if selection is not None and shot_id != selection["shot_id"]:
            continue
        prompt = (
            "First reference: exact character identity only. Second reference: "
            "exact room layout, fixed empty bowl and camera viewpoint only. "
            + ("Third reference: visual style only, not its subject or objects. "
               if "style_lock_text" not in scope else
               "Apply the following frozen visual style lock, not an additional image: "
               + scope["style_lock_text"] + "\n")
            + "One dog, fixed low full-body camera, same scene and lighting. "
            + scope["bowl_anchor"] + ". " + shot["still_prompt"]
        )
        tasks.append({
            "task_id": shot_id,
            "seed": int(digest(canonical({"scope_digest": scope_digest, "shot_id": shot_id}))[:15], 16),
            "positive_prompt": prompt,
            "positive_prompt_sha256": digest(prompt.replace("\r\n", "\n").encode("utf-8")),
            "negative_prompt_sha256": digest(b""),
            "assets": assets,
        })
    if round_preview["tasks"] != tasks:
        raise _fail()
    return scope, tasks


def _ancestors(graph: dict, node_id: str) -> set[str]:
    # 02. Follow actual links, not merely the presence of three LoadImage nodes.
    result, pending = set(), [node_id]
    while pending:
        key = pending.pop()
        if key in result:
            continue
        result.add(key)
        for value in graph[key]["inputs"].values():
            if (isinstance(value, list) and len(value) == 2
                and isinstance(value[0], str) and value[0] in graph
                and type(value[1]) is int):
                pending.append(value[0])
    return result


def _build(module, task: dict, scope_digest: str) -> tuple[dict, dict]:
    # 03. Same verified renderer builder, NO legacy trigger, LoRA or C8B asset.
    names = [asset["name"] for asset in task["assets"]]
    aliases = [f"PicotooPet/research/waiting/{scope_digest}/{name}" for name in names]
    prefix = f"PicotooPet_Research/waiting/{scope_digest}/{task['task_id']}"
    job = {"id": "WAIT_" + task["task_id"], "refs": names, "seeds": [task["seed"]],
           "prompt": task["positive_prompt"], "w": 864, "h": 1536}
    graph = module.build(job, task["seed"], aliases)
    if not isinstance(graph, dict) or not graph:
        raise _fail()
    nodes = list(graph.values())
    if any("lora" in node["class_type"].lower() for node in nodes):
        raise _fail()
    loads = [(key, node) for key, node in graph.items() if node["class_type"] == "LoadImage"]
    if ([node["inputs"]["image"] for _, node in loads] != aliases
        or len([node for node in nodes if node["class_type"] == "ReferenceLatent"]) != 2 * len(names)
        or len([node for node in nodes if node["class_type"] == "SaveImage"]) != 1
        or len([node for node in nodes if node["class_type"] == "RandomNoise"]) != 1
        or graph["4"]["class_type"] != "CLIPTextEncode"
        or graph["4"]["inputs"]["text"] != task["positive_prompt"]
        or graph["20"]["class_type"] != "EmptyFlux2LatentImage"
        or graph["21"]["class_type"] != "Flux2Scheduler"
        or any((graph[key]["inputs"]["width"], graph[key]["inputs"]["height"]) != (864, 1536)
               for key in ("20", "21"))
        or graph["21"]["inputs"]["steps"] != 4
        or graph["23"]["inputs"]["noise_seed"] != task["seed"]
        or graph["24"]["inputs"]["model"] != ["1", 0]
        or graph["27"]["class_type"] != "SaveImage"
        or not {key for key, _ in loads} <= _ancestors(graph, "27")):
        raise _fail()
    graph["27"]["inputs"]["filename_prefix"] = prefix
    models = {}
    for node in nodes:
        kind = node["class_type"]
        if kind not in MODEL_SELECTORS:
            if kind.endswith("Loader"):
                raise _fail()
            continue
        category, field = MODEL_SELECTORS[kind]
        name = node["inputs"][field]
        if not isinstance(name, str) or not NAME.fullmatch(name) or not name.endswith(".safetensors"):
            raise _fail()
        if kind in models:
            raise _fail()
        models[kind] = (category, name)
    # 03a. The private renderer SHA pins the exact local model selectors.
    #      Do not accept a similarly named alternate model or a legacy LoRA.
    if models != {
        "UNETLoader": ("diffusion_models", "flux-2-klein-4b-fp8.safetensors"),
        "CLIPLoader": ("text_encoders", "qwen_3_4b.safetensors"),
        "VAELoader": ("vae", "flux2-vae.safetensors"),
    }:
        raise _fail()
    return graph, models


def prepare(*, round_file: Path, runner: Path, asset_files: dict[str, Path],
            comfy_root: Path, output_dir: Path) -> dict:
    # 04. Verify the exact private builder before importing its source bytes.
    runner_raw = bridge._read_regular(_safe_path(runner), max_bytes=128_000)
    if runner.name != "run_flux_board.py" or digest(runner_raw) != bridge.RUNNER_SHA256:
        raise ValueError("WAITING_DRAFT_RENDERER_SOURCE_MISMATCH")
    preview = bridge._read_json(_safe_path(round_file))
    scope, tasks = _scope(preview)
    if set(asset_files) != set(ROLE_ORDER):
        raise _fail()
    entries = {"WAITING_DRAFT_SCOPE.json": canonical(preview)}
    # Preserve every registered byte, including the non-image style lock.
    for ref in scope["assets"]:
        role = ref["role"]
        raw = bridge._read_regular(_safe_path(asset_files[role]), max_bytes=32 * 1024 * 1024)
        if len(raw) != ref["bytes"] or digest(raw) != ref["sha256"]:
            raise _fail()
        if role == "style" and "style_lock_text" in scope:
            if raw != scope["style_lock_text"].encode("utf-8"):
                raise _fail()
            entries["assets/style.txt"] = raw
        else:
            asset = next(item for item in tasks[0]["assets"] if Path(item["name"]).stem == role)
            entries["assets/" + asset["name"]] = raw

    module = types.ModuleType("_waiting_sha_pinned_flux_builder")
    module.__file__ = str(runner)
    exec(compile(runner_raw.decode("utf-8-sig"), runner.name, "exec"), module.__dict__)
    if not callable(getattr(module, "build", None)):
        raise _fail()

    # 05. Hash the three actual local model files once, streaming. Runtime
    #     must rehash/pin them; CPU preparation is not inference validation.
    model_map = None
    model_hashes = {}
    request_tasks = []
    for task in tasks:
        graph, models = _build(module, task, scope["scope_digest"])
        if model_map is None:
            model_map = models
            for category, name in models.values():
                file = _safe_path(comfy_root / "models" / category / name)
                with file.open("rb") as stream:
                    model_hashes[name] = hashlib.file_digest(stream, "sha256").hexdigest()
        elif models != model_map:
            raise _fail()
        shot = task["task_id"]
        graph_raw = canonical(graph)
        entries[f"workflows/{shot}.json"] = graph_raw
        entries[f"prompts/{shot}.positive.txt"] = task["positive_prompt"].encode("utf-8")
        entries[f"prompts/{shot}.negative.txt"] = b""
        frozen = {k: v for k, v in task.items() if k != "positive_prompt"}
        frozen.update(task_type="gen.keyframe", workflow_sha256=digest(graph_raw), model_sha256=model_hashes)
        request_tasks.append(frozen)
        entries[f"tasks/{shot}.json"] = canonical(frozen)
    entries["MODEL_IDENTITIES.json"] = canonical([
        {"path": f"{category}/{name}", "sha256": model_hashes[name]}
        for category, name in model_map.values()
    ])

    # 06. Deterministic ZIP, create-only output, no machine paths or secrets.
    target = _safe_path(output_dir)
    if target.exists() or not target.parent.is_dir():
        raise ValueError("WAITING_DRAFT_FRESH_DIRECTORY_REQUIRED")
    target.mkdir()
    bundle = target / "waiting-draft.zip"
    with zipfile.ZipFile(bundle, "x", compression=zipfile.ZIP_DEFLATED) as archive:
        for name, raw in sorted(entries.items()):
            info = zipfile.ZipInfo(name)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o100600 << 16
            archive.writestr(info, raw)
    with bundle.open("rb") as stream:
        bundle_sha = hashlib.file_digest(stream, "sha256").hexdigest()
    request = {
        "experiment_id": ("waiting-candidate-" + scope["scope_digest"]
                          if scope["source"].get("selection") is not None
                          else "waiting-" + scope["source"]["creative_package_id"]),
        "package_sha256": bundle_sha, "tasks": request_tasks, "expires_seconds": 3600,
        "waiting_draft": {"source": scope["source"], "scope_digest": scope["scope_digest"]},
    }
    _write_new(target / "round-request.json", canonical(request))
    _write_new(target / "preview-receipt.json", canonical({
        "bundle_sha256": bundle_sha, "scope_digest": scope["scope_digest"],
        "task_count": len(tasks), "renderer_source_sha256": bridge.RUNNER_SHA256,
        "gpu_post": 0, "execution_authorized": False, "reference_approved": False,
    }))
    return request


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("round-file", "runner", "character", "scene", "style", "output-dir"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    raw = bridge._read_regular(_safe_path(args.runner), max_bytes=128_000)
    if digest(raw) != bridge.RUNNER_SHA256:
        raise ValueError("WAITING_DRAFT_RENDERER_SOURCE_MISMATCH")
    root, _ = runner_installation_paths(raw)
    request = prepare(round_file=args.round_file, runner=args.runner,
                      asset_files={role: getattr(args, role) for role in ROLE_ORDER},
                      comfy_root=root, output_dir=args.output_dir)
    print("WAITING_DRAFT_PREPARED=PASS; GPU_POST=0; BUNDLE_SHA256=" + request["package_sha256"])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
