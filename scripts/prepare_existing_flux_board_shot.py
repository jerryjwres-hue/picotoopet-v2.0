#!/usr/bin/env python3
"""CPU-only handoff to the ACTUAL, previously successful FLUX.2 board runner.

This tool never starts ComfyUI or calls run_flux_board.main(). The verified
legacy runner retains responsibility for model nodes and image generation.
Input and output are unapproved CREATIVE DRAFTS, not ProductionPlans.
"""

from __future__ import annotations

import argparse
import hashlib
import types
import json
import re
import stat
import tempfile
from pathlib import Path

RUNNER_SHA256 = "fba9b6f004871664c92c75f1c36170a17ceef89b47f3a2c71032df472405d2bd"
LORA_V2_SHA256 = "5972e7f782e3e4ed16b764441fdb66d638cb6a8ba85fb8226d95feeb98e8eb70"
LORA_V2_SIZE = 46_223_616
C8B_MASTER_SHA256 = "c6d7e556b8047d06d6ba7c408e8fdde26d3d16dd59d3c029e901847beac8f59b"
# B1 full SHA is not present in the directly inspectable inventory report.
# An exact SHA is supplied by the Windows-side evidence and rehashed here.
# This does not certify an approved Core asset or a matched scene geometry.
SHA_PATTERN = re.compile(r"[0-9a-f]{64}\Z")
SHOT_PATTERN = re.compile(r"S0[1-3]\Z")
FILENAME_PATTERN = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,120}\Z")
REQUEST_SCHEMA = "picotoo.existing-flux-board-shot.v1"
MANIFEST_SCHEMA = "picotoo.existing-flux-board-handoff.v1"

# 01. A bounded one-shot visual experiment, not another production profile.
#     Reserve two variants; the old UI and map contract never select this mode.
STYLE_PILOT_MAP = "picotoo.flux-style-pilot-reference-map.v1"
STYLE_PILOT_STRENGTHS = {9000: 0.0, 9001: 0.35}

# 02. One independent character design candidate, no frozen story/scene.
CHARACTER_REQUEST_SCHEMA = "picotoo.flux-character-master-request.v1"
STYLE_FIRST_REQUEST_SCHEMA = "picotoo.flux-style-first-character-request.v1"
# 01. Pin the exact selected private research frame, not an arbitrary
#     image mislabeled as style (especially not the old synthetic MASTER).
STYLE_FIRST_REFERENCE_SHA256 = "1dc1f01b70fbd7adf6d93f3e3af014b6de80989dd205c460249ba089090d8b56"
STYLE_FIRST_PROMPT = (
    "Create a NEW original adult Alaskan malamute character design from scratch. "
    "Use the sole image only as a visual-language reference, not as a character to copy. "
    "A compact, sturdy, round-bodied adult malamute with a broad plush chest, thick "
    "short-looking legs, very wide soft paws, a broad rounded muzzle, full cheeks, "
    "small triangular upright ears, and a naturally curled bushy tail. "
    "Distinct black upper coat, cream eyebrow spots, pale cream cheek patches, white "
    "muzzle and chest and white lower legs, amber eyes, a visibly two-tone pink-and-black "
    "nose with a substantial bright pink patch on the nose's right half, "
    "and a plain light green triangular neck scarf. "
    "Design coherent soft sculpted fur clumps, a rounded silhouette, subtle expressive "
    "eyelids and a mildly skeptical comic side glance. Warm, appealing, stylized 3D "
    "animated short-film art direction, natural four-legged canine anatomy, tactile "
    "soft fur volumes, broad soft lighting, subtle depth and simplified surfaces. "
    "One dog, three-quarter full body, all four paws, both ears and tail in frame, "
    "generous margins, plain warm neutral studio background. No furniture, bowl, "
    "food, lettering, logo, additional animals, photorealistic fur detail or felt doll. "
    "Do not reproduce the reference dog's individual markings or exact character design."
)
CHARACTER_BATCH_SCHEMA = "picotoo.flux-character-master-batch.v1"
CHARACTER_HANDOFF_SCHEMA = "picotoo.flux-character-master-handoff.v1"
CHARACTER_STRENGTH = 0.35
CHARACTER_SEED = 6486021636106108353
CHARACTER_PROMPT = (
    "Design an original stylized 3D animated Maotai character master, one adult "
    "Alaskan malamute only, three-quarter standing full body, all four paws visible, "
    "tail and ears entirely within frame, clean readable silhouette, generous margin. "
    "First reference supplies identity ONLY: preserve the exact black, cream and white "
    "facial markings, nose pigmentation, distinctive coat markings and green neck scarf; "
    "do not preserve its former rendering style or slim proportions. "
    "Second reference supplies general artistic treatment ONLY, not its character, "
    "markings, pose or environment. Redesign the anatomy as a broad, compact, sturdy "
    "malamute: fuller cheeks and chest, broad soft muzzle, thick short-looking limbs, "
    "wide rounded paws, natural canine anatomy, plush coherent layered fur masses "
    "rather than excessively sharp individual strands. Expressive relaxed eyelids, "
    "subtle eyebrow attitude and curious understated comic personality. "
    "Original high-end stylized animated-film sculpture and soft warm studio lighting, "
    "gentle shadows, simple neutral matte backdrop, no furniture, food, bowl, room, "
    "extra animals, lettering or logo. Not a felt doll, not photorealistic, not a "
    "fox or shiba, no oversized cartoon head, no human anatomy."
)

# 01. Source profile selects a closed draft geometry, not arbitrary dimensions.
CORE_DRAFT_PROFILES = {
    "video.vertical.v1": ("flux2.still.864x1536.v1", 864, 1536),
    "video.landscape.v1": ("flux2.still.832x480.v1", 832, 480),
}


def _bad(reason: str) -> ValueError:
    return ValueError("FLUX_EXISTING_BOARD_" + reason)


def _json_pairs(values: list[tuple[str, object]]) -> dict:
    # 01. A repeated key must never silently replace a frozen SHA or prompt.
    output: dict = {}
    for key, value in values:
        if key in output:
            raise _bad("DUPLICATE_JSON_KEY")
        output[key] = value
    return output


def _read_json(path: Path) -> dict:
    raw = _read_regular(path, max_bytes=256_000)
    value = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=_json_pairs)
    if not isinstance(value, dict):
        raise _bad("REQUEST_SCHEMA_INVALID")
    return value


def _read_regular(path: Path, *, max_bytes: int = 80_000_000) -> bytes:
    # 02. Do not dereference symlinks or trust truncated/max-size files.
    if path.is_symlink() or not path.is_file():
        raise _bad("INPUT_NOT_REGULAR")
    item = path.stat()
    if not stat.S_ISREG(item.st_mode) or item.st_size < 1 or item.st_size > max_bytes:
        raise _bad("INPUT_SIZE_INVALID")
    raw = path.read_bytes()
    if len(raw) != item.st_size:
        raise _bad("INPUT_CHANGED_DURING_READ")
    return raw


def _sha(raw: bytes) -> str:
    return hashlib.sha256(raw).hexdigest()


def _validate_sha(value: object) -> str:
    if not isinstance(value, str) or SHA_PATTERN.fullmatch(value) is None:
        raise _bad("SHA256_REQUIRED")
    return value


def _resolve_ref(root: Path, relative: object) -> Path:
    # 03. Original runner interprets refs relative to the runner script.
    #     Do not allow absolute paths, nested links or directory traversal.
    if not isinstance(relative, str) or not relative or "\\" in relative:
        raise _bad("REFERENCE_RELATIVE_PATH_INVALID")
    parts = Path(relative).parts
    if Path(relative).is_absolute() or any(part in (".", "..") for part in parts):
        raise _bad("REFERENCE_RELATIVE_PATH_INVALID")
    candidate = root.joinpath(*parts)
    if not candidate.resolve().is_relative_to(root.resolve()):
        raise _bad("REFERENCE_ESCAPES_RUNNER")
    current = root
    for part in parts:
        current = current / part
        if current.is_symlink():
            raise _bad("REFERENCE_SYMLINK_DENIED")
    return candidate


def prepare(
    *,
    request_file: Path,
    runner_file: Path,
    lora_file: Path,
    output_dir: Path,
    pilot_strength: float | None = None,
    character_only: bool = False,
) -> dict:
    """Create one verified legacy jobs JSON and exact-node graph, with no GPU."""
    # 04. The *original* source is SHA pinned, so import may not silently
    #     execute an unrelated or newly edited local Python program.
    runner_raw = _read_regular(runner_file, max_bytes=128_000)
    if _sha(runner_raw) != RUNNER_SHA256:
        raise _bad("RUNNER_SOURCE_SHA_MISMATCH")
    if runner_file.name != "run_flux_board.py":
        raise _bad("RUNNER_NAME_INVALID")

    request_raw = _read_regular(request_file, max_bytes=256_000)
    spec = json.loads(request_raw.decode("utf-8-sig"), object_pairs_hook=_json_pairs)
    if not isinstance(spec, dict):
        raise _bad("REQUEST_SCHEMA_INVALID")
    character_sha = _sha(request_raw) if character_only else None
    style_first = character_only and spec.get("schema") == STYLE_FIRST_REQUEST_SCHEMA
    if character_only:
        # 01. Closed request schema: no caller prompt, scene, package, or graph.
        source_note = spec.get("target_reference_source")
        if (
            pilot_strength is not None
            or set(spec) != {"schema", "references", "target_reference_source"}
            or spec["schema"] not in (CHARACTER_REQUEST_SCHEMA, STYLE_FIRST_REQUEST_SCHEMA)
            or not isinstance(source_note, str) or not 1 <= len(source_note.strip()) <= 500
            or any(ord(ch) < 32 for ch in source_note)
        ):
            raise _bad("CHARACTER_MASTER_REQUEST_INVALID")
        spec = {**spec, "shot_id": "CHARACTER_MASTER", "seed": CHARACTER_SEED,
                "prompt": STYLE_FIRST_PROMPT if style_first else CHARACTER_PROMPT,
                "source_output_profile": "character.style-first.v1" if style_first else "character.master.v1"}
    elif spec.get("schema") != REQUEST_SCHEMA:
        raise _bad("REQUEST_SCHEMA_INVALID")
    # 02. Core packages, legacy StoryPacks and independent character designs
    #     have distinct evidence identities. Never invent a package digest.
    core_source = not character_only and "creative_package_sha256" in spec
    if core_source:
        _validate_sha(spec.get("creative_package_sha256"))
        _validate_sha(spec.get("keyframe_kit_digest"))
        if "source_storypack_sha256" in spec:
            raise _bad("SOURCE_SCOPE_CONFLICT")
    elif not character_only:
        _validate_sha(spec.get("source_storypack_sha256"))
    shot_id = spec.get("shot_id")
    if not isinstance(shot_id, str) or (
        not re.fullmatch(r"[A-Za-z0-9_.-]{1,80}", shot_id) if (core_source or character_only)
        else SHOT_PATTERN.fullmatch(shot_id) is None
    ):
        raise _bad("SHOT_ID_INVALID")
    if core_source and (shot_id in (".", "..")
        or type(spec.get("order")) is not int or not 1 <= spec["order"] <= 3
        or type(spec.get("variant")) is not int or not 0 <= spec["variant"] <= 10000):
        raise _bad("SHOT_VARIANT_INVALID")
    # 01a. Pilot opt-in is a function argument from the bounded batch path,
    #      never an untrusted request-file override of the legacy contract.
    if pilot_strength is not None and (
        not core_source or spec["order"] != 1
        or spec["variant"] not in STYLE_PILOT_STRENGTHS
        or pilot_strength != STYLE_PILOT_STRENGTHS[spec["variant"]]
    ):
        raise _bad("STYLE_PILOT_SCOPE_INVALID")
    strength = CHARACTER_STRENGTH if character_only else (
        0.9 if pilot_strength is None else pilot_strength
    )
    seed = spec.get("seed")
    if type(seed) is not int or not 0 <= seed < 2**64:
        raise _bad("SEED_INVALID")
    prompt = spec.get("prompt")
    if not isinstance(prompt, str) or not 10 <= len(prompt) <= 10_000:
        raise _bad("PROMPT_TRIGGER_INVALID")
    # 01b. Legacy identity conditioning remains mandatory. Both pilot
    #      weights deliberately omit the old trigger to isolate LoRA strength.
    if pilot_strength is None and not character_only:
        if "mtai_dog" not in prompt.split(","):
            raise _bad("PROMPT_TRIGGER_INVALID")
    elif re.search(r"\bmtai_dog\b", prompt, flags=re.IGNORECASE):
        raise _bad("STYLE_PILOT_TRIGGER_PRESENT")
    source_profile = spec.get("source_output_profile")
    if not character_only and source_profile not in (
        tuple(CORE_DRAFT_PROFILES) if core_source else ("p0_landscape", "design_portrait")
    ):
        raise _bad("SOURCE_PROFILE_UNKNOWN")

    # 05. A frozen Core package selects its exact draft geometry. Historical
    #     standalone StoryPack requests retain their portrait draft semantics.
    #     Neither route certifies rendered pixels or grants production rights.
    draft_profile, width, height = CORE_DRAFT_PROFILES[
        "video.landscape.v1" if character_only else (
            source_profile if core_source else "video.vertical.v1"
        )
    ]
    references = spec.get("references")
    if not isinstance(references, list) or not (1 if style_first else 2) <= len(references) <= 4:
        raise _bad("REFERENCE_COUNT_INVALID")
    if character_only and len(references) != (1 if style_first else 2):
        raise _bad("REFERENCE_COUNT_INVALID")
    if pilot_strength is not None and (
        len(references) < 3 or not isinstance(references[-1], dict)
        or references[-1].get("role") != "style_reference"
    ):
        raise _bad("STYLE_PILOT_REFERENCE_REQUIRED")
    expected_roles = ("style_reference",) if style_first else (
        ("character_master", "style_reference") if character_only else ("character_master", "scene_master")
    )
    observed: list[dict] = []
    legacy_refs: list[str] = []
    for index, entry in enumerate(references):
        if not isinstance(entry, dict):
            raise _bad("REFERENCE_SCHEMA_INVALID")
        role = entry.get("role")
        if index < 2 and role != expected_roles[index]:
            raise _bad("REFERENCE_ORDER_INVALID")
        if index >= 2 and role not in ("prop", "layout") and not (
            pilot_strength is not None and index == len(references) - 1
            and role == "style_reference"
        ):
            raise _bad("REFERENCE_ROLE_INVALID")
        relative = entry.get("relative_path")
        path = _resolve_ref(runner_file.parent, relative)
        if not FILENAME_PATTERN.fullmatch(path.name):
            raise _bad("REFERENCE_FILENAME_INVALID")
        expected_sha = _validate_sha(entry.get("sha256"))
        data = _read_regular(path)
        if _sha(data) != expected_sha:
            raise _bad("REFERENCE_SHA_MISMATCH")
        if style_first and expected_sha != STYLE_FIRST_REFERENCE_SHA256:
            raise _bad("STYLE_FIRST_REFERENCE_MISMATCH")
        if not style_first and index == 0 and expected_sha != C8B_MASTER_SHA256:
            raise _bad("NOT_APPROVED_C8B_IDENTITY_SOURCE")
        # B1 full SHA has not been independently attested in this repo.
        # Only the selected local bytes are checked; Core identity/approval
        # remain false until authenticated registry verification.
        observed.append({
            "role": role, "relative_path": relative,
            "sha256": expected_sha, "bytes": len(data),
        })
        legacy_refs.append(relative)
    # 01. The original runner stages by basename; two different directories
    #     with the same basename would silently bind the last copied image.
    if (len(set(legacy_refs)) != len(legacy_refs)
        or len({Path(item).name.casefold() for item in legacy_refs}) != len(legacy_refs)):
        raise _bad("DUPLICATE_REFERENCES")

    # 06. The current LoRA is v2 only; archived v1 is never a fallback.
    if lora_file.is_symlink() or lora_file.name != "maotai_lora_v2.safetensors":
        raise _bad("LORA_V2_FILENAME_INVALID")
    lora_bytes = _read_regular(lora_file)
    if len(lora_bytes) != LORA_V2_SIZE or _sha(lora_bytes) != LORA_V2_SHA256:
        raise _bad("LORA_V2_SHA_MISMATCH")

    # 07. Execute *the exact bytes already verified*, not a second disk
    #     read between digest verification and module loading (TOCTOU).
    #     The pinned original source only starts ComfyUI in main(); this
    #     module is deliberately named differently, so main() never runs.
    module = types.ModuleType("_picotoo_sha_pinned_original_flux_board")
    module.__file__ = str(runner_file)
    exec(compile(runner_raw.decode("utf-8-sig"), runner_file.name, "exec"),
         module.__dict__)
    if not callable(getattr(module, "build", None)):
        raise _bad("RUNNER_BUILD_NOT_FOUND")

    # 07. Preserve the exact original FLUX node logic (ReferenceLatent,
    #     LoraLoaderModelOnly, Flux2Scheduler) by calling its existing build().
    job = {
        # 02. Per-package, shot and variant output prefixes prevent a reroll
        #     from overwriting or being confused with another candidate.
        "id": ("CM_" + character_sha[:24] if character_only else (
            f"P0_{spec['creative_package_sha256'][:16]}_S{spec['order']:02d}_v{spec['variant']:05d}"
            if core_source else "P0_" + shot_id
        )),
        "refs": legacy_refs,
        "seeds": [seed],
        "prompt": prompt,
        # 03. Omit the job field entirely, rather than using strength zero.
        **({} if style_first else {"lora": {"name": lora_file.name, "strength": strength}}),
        "w": width,
        "h": height,
    }
    node_refs = ["PTV2_" + Path(item).name for item in legacy_refs]
    graph = module.build(job, seed, node_refs)
    if (not isinstance(graph, dict)
        or (style_first and (
            any("lora" in str(node.get("class_type", "")).lower() for node in graph.values())
            or graph.get("24", {}).get("inputs", {}).get("model") != ["1", 0]
            or [node.get("inputs", {}).get("image") for node in graph.values()
                if node.get("class_type") == "LoadImage"] != node_refs
        ))
        or (not style_first and (
            graph.get("6", {}).get("class_type") != "LoraLoaderModelOnly"
            or graph["6"]["inputs"].get("strength_model") != strength
        ))
        or graph["4"]["inputs"].get("text") != prompt
        or graph["20"]["inputs"].get("width") != width
        or graph["20"]["inputs"].get("height") != height
        or ((character_only or source_profile == "video.landscape.v1") and (
            graph.get("21", {}).get("class_type") != "Flux2Scheduler"
            or graph["21"]["inputs"].get("width") != width
            or graph["21"]["inputs"].get("height") != height))
        or graph["23"]["inputs"].get("noise_seed") != seed
        or graph["27"]["inputs"].get("filename_prefix") != "PTV2_" + job["id"]):
        raise _bad("LEGACY_GRAPH_CONTRACT_MISMATCH")
    for index, name in enumerate(node_refs):
        if graph.get(str(100 + 10 * index), {}).get("inputs", {}).get("image") != name:
            raise _bad("GRAPH_REFERENCES_CHANGED")

    # 08. Write separately from the legacy runner directory. Running
    #     run_flux_board.main() is deliberately NOT part of this tool.
    if output_dir.is_symlink() or not output_dir.is_dir() or any(output_dir.iterdir()):
        raise _bad("OUTPUT_DIR_MUST_BE_EMPTY")
    legacy_jobs = {"out": "keyframes_p0_new_review", "jobs": [job]}
    files = {
        "flux_board_single_job.json": legacy_jobs,
        "flux_board_candidate_api_graph.json": graph,
    }
    as_bytes = {
        name: json.dumps(value, ensure_ascii=False, sort_keys=True,
                         separators=(",", ":")).encode("utf-8") + b"\n"
        for name, value in files.items()
    }
    manifest = {
        "schema": CHARACTER_HANDOFF_SCHEMA if character_only else MANIFEST_SCHEMA,
        "runner_source_sha256": RUNNER_SHA256,
        **({"character_request_sha256": character_sha,
            "target_reference_source_operator_note": spec["target_reference_source"],
            "target_attribution_verified": False}
           if character_only else (
               {"creative_package_sha256": spec["creative_package_sha256"],
                "keyframe_kit_digest": spec["keyframe_kit_digest"],
                "order": spec["order"], "variant": spec["variant"]}
               if core_source else {"source_storypack_sha256": spec["source_storypack_sha256"]}
           )),
        "source_output_profile": source_profile,
        "draft_still_profile": draft_profile,
        "source_profile_conversion_performed": False,
        "target_geometry_verified": False,
        **({"style_first": True, "character_master_sha256": None}
           if style_first else {"character_master_sha256": C8B_MASTER_SHA256}),
        **({"style_reference_sha256": observed[0 if style_first else 1]["sha256"]}
           if character_only else {
               "scene_source_sha256": observed[1]["sha256"],
               "scene_local_bytes_verified": True,
               "scene_core_artifact_binding_verified": False,
               "scene_owner_approval_verified": False,
           }),
        "lora_v2_sha256": None if style_first else LORA_V2_SHA256,
        "lora_strength": None if style_first else strength,
        **({"style_pilot": True} if pilot_strength is not None else {}),
        "references": observed,
        "shot_id": shot_id,
        "seed": seed,
        "job_file_sha256": _sha(as_bytes["flux_board_single_job.json"]),
        "api_graph_sha256": _sha(as_bytes["flux_board_candidate_api_graph.json"]),
        "graph_canonical_sha256": _sha(as_bytes["flux_board_candidate_api_graph.json"].rstrip(b"\n")),
        "input_state": "LOCAL_BYTES_VERIFIED_CREATIVE_DRAFT",
        "production_authorized": False,
        "owner_approved": False,
        "gpu_post": 0,
        "existing_runner_executed": False,
        "needs_manual_review": True,
    }
    as_bytes["flux_board_handoff_manifest.json"] = (
        json.dumps(manifest, sort_keys=True, ensure_ascii=False,
                   separators=(",", ":")).encode("utf-8") + b"\n"
    )
    for name, raw in as_bytes.items():
        (output_dir / name).write_bytes(raw)
    return manifest


def resolve_reusable_bindings(package_file: Path, package_sha: str,
                              catalog_file: Path, selected_shot: str | None = None) -> dict:
    """Project explicitly bound local draft assets onto the frozen Bible."""
    from prepare_local_keyframe_batch import read_package, keyframes

    package = read_package(package_file, package_sha)
    _, frames = keyframes(package, allow_vertical_guidance=True, allow_i2v_guidance=True)
    bible = package["stage_results"]["video_bible.v1"]
    catalog = _read_json(catalog_file)
    # 01. This is a reusable local binding preference, not another asset
    #     registry or an Owner approval. Require the entire exact subject.
    if (set(catalog) != {"schema", "subject", "character_master", "scenes"}
        or catalog["schema"] != "picotoo.flux-reusable-draft-bindings.v1"
        or not isinstance(catalog["subject"], dict)
        or catalog["subject"] != bible.get("subject")
        or catalog["subject"].get("kind") != "PET"
        or bible.get("product", False) is not None):
        raise _bad("REUSABLE_SUBJECT_OR_PRODUCT_MISMATCH")
    character = catalog["character_master"]
    if (not isinstance(character, dict) or set(character) != {"role", "relative_path", "sha256"}
        or character["role"] != "character_master"
        or character["sha256"] != C8B_MASTER_SHA256):
        raise _bad("REUSABLE_CHARACTER_MISMATCH")
    # 02. Exact scene specification, including environment/light/palette;
    #     a similar name or generic room ID never authorizes reuse.
    scenes = catalog["scenes"]
    bible_scenes = bible.get("scenes")
    bible_shots = bible.get("shots")
    if (not isinstance(scenes, list) or not 1 <= len(scenes) <= 32
        or not isinstance(bible_scenes, list) or not isinstance(bible_shots, list)
        or len(bible_shots) != len(frames)
        or any(not isinstance(item, dict) or set(item) != {"scene", "references"}
               or not isinstance(item["scene"], dict) for item in scenes)
        or any(not isinstance(item, dict) for item in bible_scenes + bible_shots)):
        raise _bad("REUSABLE_SCENE_SCHEMA_INVALID")
    by_scene = {item.get("scene_id"): item for item in bible_scenes}
    by_shot = {item.get("shot_id"): item for item in bible_shots}
    if len(by_scene) != len(bible_scenes) or len(by_shot) != len(bible_shots):
        raise _bad("REUSABLE_BIBLE_IDENTITY_INVALID")
    wanted = [frame for frame in frames if selected_shot is None or frame["shot_id"] == selected_shot]
    if not wanted:
        raise _bad("CORE_SHOT_REFERENCES_MISSING")
    mapped = {}
    for frame in wanted:
        shot = by_shot.get(frame["shot_id"])
        if (shot is None or shot.get("order") != frame["order"]
            or "SUBJECT" not in shot.get("featured", [])):
            raise _bad("REUSABLE_SHOT_SCOPE_MISMATCH")
        scene = by_scene.get(shot.get("scene_id"))
        matches = [item for item in scenes if item["scene"] == scene]
        if scene is None or len(matches) != 1:
            raise _bad("REUSABLE_SCENE_BINDING_MISSING_OR_AMBIGUOUS")
        refs = matches[0]["references"]
        # 03. Only a scene master is reusable automatically. Per-shot props
        #     and layout images require the original explicit package map.
        if (not isinstance(refs, list) or len(refs) != 1
            or not isinstance(refs[0], dict)
            or set(refs[0]) != {"role", "relative_path", "sha256"}
            or refs[0]["role"] != "scene_master"):
            raise _bad("REUSABLE_SCENE_REFERENCE_INVALID")
        mapped[frame["shot_id"]] = [dict(character), dict(refs[0])]
    # The existing prepare() verifies actual file hashes, roles, and LoRA
    # before any graph is built. No source rights or visual PASS is inferred.
    return {"schema": "picotoo.flux-board-reference-map.v1",
            "creative_package_sha256": package_sha, "shots": mapped}


def _resolve_draft_guidance(package: dict, value: object, runner_dir: Path) -> tuple[str, dict]:
    """Resolve explicitly selected local draft guidance, never a production grant.

    The frozen package and its reviewed motion digest remain unchanged. The only
    supported text operations are the verified style suffix and an exact
    bowl-location disambiguation bound to the existing dynamic motion.
    """
    if not isinstance(value, dict) or value.get("schema") != "picotoo.flux-draft-guidance.v1":
        raise _bad("DRAFT_GUIDANCE_SCHEMA_INVALID")
    if not set(value) <= {"schema", "style", "bowl_location"} or len(value) < 2:
        raise _bad("DRAFT_GUIDANCE_SCHEMA_INVALID")
    style_text = ""
    proof = {
        "schema": value["schema"], "scope": "CREATIVE_DRAFT_ONLY",
        "owner_approval_verified": False, "production_authorized": False,
    }
    if "style" in value:
        style = value["style"]
        if not isinstance(style, dict) or set(style) != {"relative_path", "sha256"}:
            raise _bad("DRAFT_STYLE_SCHEMA_INVALID")
        style_sha = _validate_sha(style["sha256"])
        style_bytes = _read_regular(
            _resolve_ref(runner_dir, style["relative_path"]), max_bytes=4096,
        )
        if _sha(style_bytes) != style_sha:
            raise _bad("DRAFT_STYLE_SHA_MISMATCH")
        try:
            style_text = style_bytes.decode("utf-8-sig").strip()
        except UnicodeDecodeError as exc:
            raise _bad("DRAFT_STYLE_TEXT_INVALID") from exc
        if (not 1 <= len(style_text) <= 2000
            or any(ord(ch) < 32 and ch not in "\n\r\t" for ch in style_text)):
            raise _bad("DRAFT_STYLE_TEXT_INVALID")
        proof["style_sha256"] = style_sha

    if "bowl_location" in value:
        location = value["bowl_location"]
        if (not isinstance(location, dict)
            or set(location) != {"motion_digest", "source", "frame_side"}):
            raise _bad("DRAFT_BOWL_LOCATION_SCHEMA_INVALID")
        digest = _validate_sha(location["motion_digest"])
        source = location["source"]
        side = location["frame_side"]
        stages = package["stage_results"]
        bible = stages["video_bible.v1"]
        marker = stages.get("dynamic_story_review.v1")
        direction = bible.get("camera_rules", {}).get("screen_direction")
        # 01. Never allow a free-form rewrite, a static-story substitution,
        #     or a direction change. The local operator selects the exact
        #     already-reviewed anchor and fixed camera-space side.
        if (
            not isinstance(marker, dict)
            or marker.get("policy") != "dynamic-pet-feeding-v1.0.0"
            or marker.get("motion_digest") != digest
            or f"dynamic_motion_digest={digest}" not in bible.get("global_continuity_notes", [])
            or not isinstance(source, str) or not 1 <= len(source) <= 80
            or f"fixed bowl position: {source}" not in bible.get("continuity_anchors", [])
            or (side, direction) not in (
                ("RIGHT", "LEFT_TO_RIGHT"), ("LEFT", "RIGHT_TO_LEFT"),
            )
        ):
            raise _bad("DRAFT_BOWL_LOCATION_SCOPE_MISMATCH")
        proof["bowl_location"] = {
            "motion_digest": digest, "source": source,
            "rendered": f"the fixed floor position on frame {side.lower()}",
            "frame_side": side,
        }
    return style_text, proof


def _apply_draft_guidance(frame: dict, style: str, proof: dict) -> str:
    """Derive one review-only render prompt, without modifying the Core kit."""
    prompt = frame["still_prompt"]
    location = proof.get("bowl_location")
    if location is not None:
        if location["source"] not in prompt:
            raise _bad("DRAFT_BOWL_LOCATION_NOT_IN_FROZEN_PROMPT")
        prompt = prompt.replace(location["source"], location["rendered"])
        if frame["order"] == 3:
            prompt += "; the pet stands beside the stationary bowl, all four paws on the floor"
    if style and style not in prompt:
        prompt += "; visual style: " + style
    if "mtai_dog" not in prompt.split(","):
        prompt = "mtai_dog, " + prompt
    # 02. Keep the existing Core still-prompt envelope; do not truncate locks.
    if len(prompt) > 5000:
        raise _bad("DRAFT_GUIDANCE_PROMPT_TOO_LONG")
    return prompt


def prepare_package_batch(*, package_file: Path, package_sha: str,
                          bindings_file: Path, runner_file: Path, lora_file: Path,
                          output_dir: Path, variant: int, selected_shot: str | None = None,
                          style_pilot: bool = False) -> dict:
    """Prepare a frozen Core Keyframe Kit with the existing FLUX builder.

    Default is all three shots; a specific shot reroll preserves all others.
    Output is a creative draft only, never a GPU submission or approval.
    """
    # 01. Reuse the already shipped ZIP/kit/bible verification and shot order.
    from prepare_local_keyframe_batch import read_package, keyframes

    if type(variant) is not int or not 0 <= variant <= 10000:
        raise _bad("SHOT_VARIANT_INVALID")
    package = read_package(package_file, package_sha)
    source_profile = package["stage_results"]["creative_brief.v1"]["output_profile_id"]
    if source_profile not in CORE_DRAFT_PROFILES:
        raise _bad("CORE_DRAFT_PROFILE_UNSUPPORTED")
    kit_digest, frames = keyframes(package, allow_vertical_guidance=True, allow_i2v_guidance=True)
    bindings = _read_json(bindings_file)
    # 01a. An independent map cannot be accidentally consumed by the
    #      installed legacy UI. Only an explicit local pilot flag admits it.
    allowed_maps = (
        ({"schema", "creative_package_sha256", "shots", "draft_guidance",
          "target_reference_source"},)
        if style_pilot else (
            {"schema", "creative_package_sha256", "shots"},
            {"schema", "creative_package_sha256", "shots", "draft_guidance"},
        )
    )
    if (set(bindings) not in allowed_maps
        or bindings["schema"] != (STYLE_PILOT_MAP if style_pilot
                                  else "picotoo.flux-board-reference-map.v1")
        or bindings["creative_package_sha256"] != package_sha
        or not isinstance(bindings["shots"], dict)
        or not set(bindings["shots"]).issubset({frame["shot_id"] for frame in frames})):
        raise _bad("CORE_REFERENCE_MAP_INVALID")
    wanted = [frame for frame in frames if selected_shot is None or frame["shot_id"] == selected_shot]
    if not wanted or any(frame["shot_id"] not in bindings["shots"] for frame in wanted):
        raise _bad("CORE_SHOT_REFERENCES_MISSING")
    if output_dir.exists() or output_dir.is_symlink() or not output_dir.parent.is_dir():
        raise _bad("OUTPUT_DIR_MUST_BE_NEW")
    style, guidance = ("", {})
    if "draft_guidance" in bindings:
        style, guidance = _resolve_draft_guidance(
            package, bindings["draft_guidance"], runner_file.parent,
        )
    pilot = None
    if style_pilot:
        # 01b. Hold composition, all input bytes and seed fixed; vary only
        #      the influence of the existing pinned LoRA across two runs.
        #      The reference attribution is an operator note, not verified rights.
        source_note = bindings["target_reference_source"]
        if (
            selected_shot is None or len(wanted) != 1 or wanted[0]["order"] != 1
            or set(bindings["shots"]) != {selected_shot}
            or variant not in STYLE_PILOT_STRENGTHS or not style
            or not isinstance(source_note, str) or not 1 <= len(source_note.strip()) <= 500
            or any(ord(ch) < 32 for ch in source_note)
        ):
            raise _bad("STYLE_PILOT_SCOPE_INVALID")
        pilot = {
            "schema": "picotoo.flux-style-pilot.v1",
            "profile": "SHORTFORM_ORIGINAL_PILOT",
            "lora_strength": STYLE_PILOT_STRENGTHS[variant],
            "reference_map_sha256": _sha(_read_regular(bindings_file, max_bytes=256_000)),
            "target_reference_source_operator_note": source_note,
            "target_attribution_verified": False,
            "production_authorized": False,
        }
    records, jobs = [], []
    # 02. Stage the entire batch privately. Missing or changed references in
    #     shot 3 must not publish a partial shot 1/2 export.
    with tempfile.TemporaryDirectory(prefix=".flux-batch-", dir=output_dir.parent) as staging:
        stage = Path(staging)
        payload = stage / "batch"
        payload.mkdir()
        for frame in wanted:
            shot_id, order = frame["shot_id"], frame["order"]
            seed_scope = "shortform-style-pilot-v1" if pilot else str(variant)
            seed = int.from_bytes(hashlib.sha256(
                f"{package_sha}|{shot_id}|{seed_scope}".encode("utf-8")).digest()[:8], "big") & ((1 << 63) - 1)
            # 03. Legacy maps keep their exact prompt behavior. An explicit
            #     draft-guidance map records a separate rendering projection.
            if guidance:
                prompt = _apply_draft_guidance(frame, style, guidance)
            else:
                prompt = frame["still_prompt"]
                if "mtai_dog" not in prompt.split(","):
                    prompt = "mtai_dog, " + prompt
            if pilot:
                # 03a. Remove the legacy trigger from BOTH pilot variants.
                #      Keep identity facts and all other prompt text identical.
                #      The old guidance path itself remains byte-compatible.
                prompt = re.sub(r"\bmtai_dog\b\s*,\s*", "", prompt,
                                flags=re.IGNORECASE)
                prompt = re.sub(r"\bmtai_dog\b", "", prompt,
                                flags=re.IGNORECASE).strip(" ,")
                #      Supersede only the earlier artistic rendering treatment.
                prompt += (
                    "; the last reference guides artistic treatment only; "
                    "apply the selected visual style instead of the earlier rendering style; "
                    "preserve Maotai's identity, original scene layout, props and opening action; "
                    "do not copy the reference character or its scene"
                )
                if len(prompt) > 5000:
                    raise _bad("DRAFT_GUIDANCE_PROMPT_TOO_LONG")
            request = {
                "schema": REQUEST_SCHEMA, "creative_package_sha256": package_sha,
                "keyframe_kit_digest": kit_digest, "source_output_profile": source_profile,
                "shot_id": shot_id, "order": order, "variant": variant, "seed": seed,
                "prompt": prompt, "references": bindings["shots"][shot_id],
            }
            request_path = stage / "request.json"
            request_path.write_text(json.dumps(request, ensure_ascii=False), encoding="utf-8")
            folder = payload / f"shot-{order:02d}"
            folder.mkdir()
            result = prepare(request_file=request_path, runner_file=runner_file,
                             lora_file=lora_file, output_dir=folder,
                             pilot_strength=pilot["lora_strength"] if pilot else None)
            # 03b. The original runner main() accepts one jobs file, loops
            #      through jobs sequentially, and copies each output as id_v1.png.
            single = _read_json(folder / "flux_board_single_job.json")
            job = single["jobs"][0]
            jobs.append(job)
            records.append({
                "runner_output_filename": job["id"] + "_v1.png",
                "shot_id": shot_id, "order": order, "seed": seed,
                "relative_directory": folder.name,
                "api_graph_sha256": result["api_graph_sha256"],
                "graph_canonical_sha256": result["graph_canonical_sha256"],
                "handoff_manifest_sha256": _sha((folder / "flux_board_handoff_manifest.json").read_bytes()),
                "still_prompt_sha256": _sha(frame["still_prompt"].encode("utf-8")),
                **({"applied_prompt_sha256": _sha(prompt.encode("utf-8"))} if guidance else {}),
                "review_checklist": frame["review_checklist"],
            })
        # 04. Unique batch destination under the original runner directory.
        #     Preparation does not execute the GPU or create the destination.
        suffix = "all" if selected_shot is None else f"s{wanted[0]['order']:02d}"
        runner_out = f"keyframes_p0_{package_sha[:16]}_v{variant:05d}_{suffix}"
        if (runner_file.parent / runner_out).exists() or (runner_file.parent / runner_out).is_symlink():
            raise _bad("RUNNER_OUTPUT_ALREADY_EXISTS")
        runner_jobs = json.dumps({"out": runner_out, "jobs": jobs}, sort_keys=True,
                                 ensure_ascii=False, separators=(",", ":")).encode("utf-8") + b"\n"
        (payload / "flux_board_jobs.json").write_bytes(runner_jobs)
        manifest = {
            "schema": "picotoo.existing-flux-board-batch.v1",
            "runner_output_directory": runner_out,
            "runner_jobs_sha256": _sha(runner_jobs),
            "creative_package_id": package["creative_package_id"],
            "creative_package_sha256": package_sha, "keyframe_kit_digest": kit_digest,
            # 05. Bind geometry to the batch; legacy reports without this field
            #     remain portrait-only in the existing collector.
            "source_output_profile": source_profile,
            "variant": variant, "selected_shot": selected_shot, "shots": records,
            **({"draft_guidance": guidance} if guidance else {}),
            **({"style_pilot": pilot} if pilot else {}),
            "production_authorized": False, "owner_approved": False, "gpu_post": 0,
        }
        (payload / "batch_manifest.json").write_bytes(
            json.dumps(manifest, sort_keys=True, ensure_ascii=False, separators=(",", ":")).encode("utf-8") + b"\n")
        # 04. No overwrite; Windows rename fails if a destination already exists.
        if output_dir.exists() or output_dir.is_symlink():
            raise _bad("OUTPUT_DIR_MUST_BE_NEW")
        payload.rename(output_dir)
    return manifest


def prepare_character_batch(*, request_file: Path, runner_file: Path,
                            lora_file: Path, output_dir: Path) -> dict:
    """Prepare one isolated, unapproved character image; no scene or story."""
    # 01. Reuse the exact builder, reference checks and atomic staging.
    if output_dir.exists() or output_dir.is_symlink() or not output_dir.parent.is_dir():
        raise _bad("OUTPUT_DIR_MUST_BE_NEW")
    with tempfile.TemporaryDirectory(prefix=".character-master-", dir=output_dir.parent) as tmp:
        payload = Path(tmp) / "batch"
        payload.mkdir()
        folder = payload / "character"
        folder.mkdir()
        proof = prepare(request_file=request_file, runner_file=runner_file,
                        lora_file=lora_file, output_dir=folder, character_only=True)
        job = _read_json(folder / "flux_board_single_job.json")["jobs"][0]
        runner_out = "character_master_" + proof["character_request_sha256"][:24]
        if (runner_file.parent / runner_out).exists() or (runner_file.parent / runner_out).is_symlink():
            raise _bad("RUNNER_OUTPUT_ALREADY_EXISTS")
        jobs_raw = json.dumps({"out": runner_out, "jobs": [job]}, sort_keys=True,
                              ensure_ascii=False, separators=(",", ":")).encode("utf-8") + b"\n"
        (payload / "flux_board_jobs.json").write_bytes(jobs_raw)
        # 02. The internal staging list has one record, not a production shot.
        batch = {
            "schema": CHARACTER_BATCH_SCHEMA,
            "character_pilot": True,
            **({"style_first": True} if proof.get("style_first") is True else {}),
            "character_request_sha256": proof["character_request_sha256"],
            "runner_output_directory": runner_out,
            "runner_jobs_sha256": _sha(jobs_raw),
            "shots": [{
                "relative_directory": folder.name,
                "runner_output_filename": job["id"] + "_v1.png",
                "applied_prompt_sha256": _sha(job["prompt"].encode("utf-8")),
                "api_graph_sha256": proof["api_graph_sha256"],
                "graph_canonical_sha256": proof["graph_canonical_sha256"],
                "handoff_manifest_sha256": _sha((folder / "flux_board_handoff_manifest.json").read_bytes()),
            }],
            "production_authorized": False, "owner_approved": False, "gpu_post": 0,
        }
        (payload / "batch_manifest.json").write_bytes(
            json.dumps(batch, sort_keys=True, ensure_ascii=False,
                       separators=(",", ":")).encode("utf-8") + b"\n")
        if output_dir.exists() or output_dir.is_symlink():
            raise _bad("OUTPUT_DIR_MUST_BE_NEW")
        payload.rename(output_dir)
    return batch


def main() -> int:
    parser = argparse.ArgumentParser(description="CPU-only FLUX.2 legacy board handoff")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--request", type=Path)
    source.add_argument("--package", type=Path)
    source.add_argument("--character-request", type=Path)
    parser.add_argument("--package-sha256")
    parser.add_argument("--reference-map", type=Path)
    parser.add_argument("--variant", type=int, default=0)
    parser.add_argument("--shot")
    parser.add_argument("--style-pilot", action="store_true")
    parser.add_argument("--runner", type=Path, required=True)
    parser.add_argument("--lora", type=Path, required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    args = parser.parse_args()
    if args.character_request is not None:
        if args.package_sha256 is not None or args.reference_map is not None or args.shot is not None or args.variant != 0 or args.style_pilot:
            parser.error("character request cannot use package options")
        result = prepare_character_batch(request_file=args.character_request, runner_file=args.runner,
                                         lora_file=args.lora, output_dir=args.output_dir)
        print("FLUX_CHARACTER_MASTER=CREATIVE_DRAFT_ONLY")
        print("BATCH_SHA256=" + _sha((args.output_dir / "batch_manifest.json").read_bytes()))
    elif args.package is not None:
        if args.package_sha256 is None or args.reference_map is None:
            parser.error("--package requires --package-sha256 and --reference-map")
        result = prepare_package_batch(package_file=args.package, package_sha=args.package_sha256,
            bindings_file=args.reference_map, runner_file=args.runner, lora_file=args.lora,
            output_dir=args.output_dir, variant=args.variant, selected_shot=args.shot,
            style_pilot=args.style_pilot)
        print("FLUX_P0_6_HANDOFF=CREATIVE_DRAFT_BATCH_ONLY")
        print("SHOT_COUNT=" + str(len(result["shots"])))
    else:
        if args.package_sha256 is not None or args.reference_map is not None or args.shot is not None or args.variant != 0 or args.style_pilot:
            parser.error("package options require --package")
        result = prepare(request_file=args.request, runner_file=args.runner,
                         lora_file=args.lora, output_dir=args.output_dir)
        print("FLUX_P0_6_HANDOFF=CREATIVE_DRAFT_ONLY")
        print("GRAPH_SHA256=" + result["api_graph_sha256"])
    print("PRODUCTION_AUTHORIZED=FALSE; GPU_POST=0")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
