"""Synthetic CPU-only acceptance for reuse of the existing real FLUX board runner."""

from __future__ import annotations

import hashlib
import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "prepare_existing_flux_board_shot.py"
sys.path.insert(0, str(SCRIPT.parent))
# 01. Import the same module used by collect_flux_batch. Synthetic SHA
#     patches must apply to both preparation and collection in this fixture.
#     Production constants remain unchanged outside the test.
import prepare_existing_flux_board_shot as module

SYNTHETIC_BUILDER = '''# Synthetic only: matches the handoff API, never runs ComfyUI.
def build(job, seed, ref_names):
    # 01. Distinct fake nodes intentionally exercise the exact requested
    #     prompt/seed/model/LoadImage/SaveImage values without GPU.
    g = {
        "4": {"class_type": "CLIPTextEncode", "inputs": {"text": job["prompt"]}},
        "24": {"class_type": "CFGGuider", "inputs": {"model": ["6" if job.get("lora") else "1", 0]}},
        "20": {"class_type": "EmptyFlux2LatentImage", "inputs": {"width": job["w"], "height": job["h"]}},
        "21": {"class_type": "Flux2Scheduler", "inputs": {"width": job["w"], "height": job["h"], "steps": 4}},
        "23": {"class_type": "RandomNoise", "inputs": {"noise_seed": seed}},
        "27": {"class_type": "SaveImage", "inputs": {"filename_prefix": "PTV2_" + job["id"]}},
    }
    if job.get("lora"):
        g["6"] = {"class_type": "LoraLoaderModelOnly", "inputs": {
            "strength_model": job["lora"]["strength"]}}
    for i, name in enumerate(ref_names):
        g[str(100+10*i)] = {"class_type": "LoadImage", "inputs": {"image": name}}
    return g
'''


def _sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


class ExistingFluxBoardHandoffTests(unittest.TestCase):
    def setUp(self):
        # 02. Every CI file is synthetic and lives in a temporary folder.
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        # 02a. macOS TMPDIR may be beneath /var -> /private/var.
        #      Normalize the fixture root, not the production reparse policy.
        self.root = Path(self.temp.name).resolve()
        self.runner = self.root / "run_flux_board.py"
        self.runner.write_text(SYNTHETIC_BUILDER, encoding="utf-8")
        (self.root / "refs_real").mkdir()
        (self.root / "refs").mkdir()
        self.character = self.root / "refs_real" / "synthetic_C8B.png"
        self.scene = self.root / "refs" / "synthetic_B1.png"
        self.character.write_bytes(b"synthetic-character-master-C8B")
        self.scene.write_bytes(b"synthetic-scene-master-B1")
        self.lora = self.root / "maotai_lora_v2.safetensors"
        self.lora.write_bytes(b"synthetic-lora-v2")
        self.request = self.root / "request.json"
        self.output = self.root / "handoff"
        self.output.mkdir()
        self.value = {
            "schema": module.REQUEST_SCHEMA,
            "source_storypack_sha256": "a" * 64,
            "source_output_profile": "p0_landscape",
            "shot_id": "S02",
            "seed": 2026112901,
            "prompt": "mtai_dog, adult malamute beside bowl in same room, single dog",
            "references": [
                {"role": "character_master", "relative_path": "refs_real/synthetic_C8B.png",
                 "sha256": _sha(self.character.read_bytes())},
                {"role": "scene_master", "relative_path": "refs/synthetic_B1.png",
                 "sha256": _sha(self.scene.read_bytes())},
            ],
        }
        self.patches = [
            patch.object(module, "RUNNER_SHA256", _sha(self.runner.read_bytes())),
            patch.object(module, "C8B_MASTER_SHA256", _sha(self.character.read_bytes())),
            patch.object(module, "LORA_V2_SHA256", _sha(self.lora.read_bytes())),
            patch.object(module, "LORA_V2_SIZE", len(self.lora.read_bytes())),
        ]
        for item in self.patches:
            item.start()
            self.addCleanup(item.stop)

    def run_prepare(self):
        self.request.write_text(json.dumps(self.value), encoding="utf-8")
        return module.prepare(
            request_file=self.request,
            runner_file=self.runner,
            lora_file=self.lora,
            output_dir=self.output,
        )

    def test_exact_legacy_build_is_reused_without_gpu_or_source_mutation(self):
        # 03. One caller-approved shot maps to one seed, one jobs spec, one
        #     embedded graph; no video, model start, network or Comfy POST.
        before = {
            p: p.read_bytes() for p in (self.runner, self.character, self.scene, self.lora)
        }
        result = self.run_prepare()
        self.assertEqual(len(list(self.output.iterdir())), 3)
        self.assertEqual(result["shot_id"], "S02")
        self.assertEqual(result["seed"], 2026112901)
        self.assertFalse(result["production_authorized"])
        self.assertFalse(result["owner_approved"])
        self.assertFalse(result["existing_runner_executed"])
        self.assertEqual(result["gpu_post"], 0)
        self.assertFalse(result["target_geometry_verified"])
        self.assertEqual(result["source_output_profile"], "p0_landscape")
        # 03b. Local scene bytes are real, but no Core artifact binding or
        #      Owner approval can be inferred from a request-supplied SHA.
        self.assertEqual(result["scene_source_sha256"], _sha(self.scene.read_bytes()))
        self.assertTrue(result["scene_local_bytes_verified"])
        self.assertFalse(result["scene_core_artifact_binding_verified"])
        self.assertFalse(result["scene_owner_approval_verified"])
        self.assertFalse(result["source_profile_conversion_performed"])
        self.assertEqual(result["draft_still_profile"], "flux2.still.864x1536.v1")
        jobs = json.loads((self.output / "flux_board_single_job.json").read_bytes())
        self.assertEqual(jobs["jobs"][0]["seeds"], [2026112901])
        self.assertEqual(jobs["jobs"][0]["lora"]["strength"], 0.9)
        self.assertEqual(jobs["jobs"][0]["refs"], [
            "refs_real/synthetic_C8B.png", "refs/synthetic_B1.png"
        ])
        graph = json.loads((self.output / "flux_board_candidate_api_graph.json").read_bytes())
        self.assertEqual(graph["100"]["inputs"]["image"], "PTV2_synthetic_C8B.png")
        self.assertEqual(graph["110"]["inputs"]["image"], "PTV2_synthetic_B1.png")
        self.assertEqual(graph["6"]["inputs"]["strength_model"], 0.9)
        self.assertEqual(graph["23"]["inputs"]["noise_seed"], 2026112901)
        for path, raw in before.items():
            self.assertEqual(path.read_bytes(), raw)
        for filename, field in [
            ("flux_board_single_job.json", "job_file_sha256"),
            ("flux_board_candidate_api_graph.json", "api_graph_sha256"),
        ]:
            self.assertEqual(_sha((self.output / filename).read_bytes()), result[field])

    def test_changed_source_or_lora_or_reference_stops_without_partial_output(self):
        # 04. A script change, wrong source reference, or LoRA mismatch
        #     must not create even one output file.
        for path, code in [
            (self.runner, "RUNNER_SOURCE_SHA_MISMATCH"),
            (self.character, "REFERENCE_SHA_MISMATCH"),
            (self.lora, "LORA_V2_SHA_MISMATCH"),
        ]:
            original = path.read_bytes()
            path.write_bytes(original + b"bad")
            with self.assertRaisesRegex(ValueError, code):
                self.run_prepare()
            self.assertEqual(list(self.output.iterdir()), [])
            path.write_bytes(original)

    def test_wrong_order_wrong_identity_and_untrusted_paths_fail_closed(self):
        # 05. Cannot accidentally train or generate from the old c001/v1,
        #     a forged SHA, a second dog, or relative path traversal.
        variations = [
            ("REFERENCE_ORDER_INVALID", lambda a: a["references"].reverse()),
            ("REFERENCE_RELATIVE_PATH_INVALID", lambda a: a["references"][0].update(
                relative_path="../private.png")),
            ("REFERENCE_RELATIVE_PATH_INVALID", lambda a: a["references"][0].update(
                relative_path=r"D:\private.png")),
            ("SHA256_REQUIRED", lambda a: a["references"][0].update(sha256="abcdef")),
            ("PROMPT_TRIGGER_INVALID", lambda a: a.update(prompt="dog by the bowl")),
            ("SHOT_ID_INVALID", lambda a: a.update(shot_id="SHOT_002")),
            ("SEED_INVALID", lambda a: a.update(seed=True)),
            ("SOURCE_PROFILE_UNKNOWN", lambda a: a.update(
                source_output_profile="invalid")),
        ]
        for code, change in variations:
            with self.subTest(code=code):
                original = json.loads(json.dumps(self.value))
                change(self.value)
                with self.assertRaisesRegex(ValueError, code):
                    self.run_prepare()
                self.assertEqual(list(self.output.iterdir()), [])
                self.value = original

    def test_deny_symlinks_reused_output_and_duplicates(self):
        # 06. Never overwrite a previous run or follow deceptive reference paths.
        self.run_prepare()
        with self.assertRaisesRegex(ValueError, "OUTPUT_DIR_MUST_BE_EMPTY"):
            self.run_prepare()
        self.output = self.root / "new-handoff"
        self.output.mkdir()
        link = self.root / "refs" / "alias.png"
        try:
            link.symlink_to(self.character)
        except (OSError, NotImplementedError):
            self.skipTest("Host cannot create symlinks")
        self.value["references"][0]["relative_path"] = "refs/alias.png"
        self.value["references"][0]["sha256"] = _sha(self.character.read_bytes())
        with self.assertRaisesRegex(ValueError, "REFERENCE_SYMLINK_DENIED"):
            self.run_prepare()
        self.assertEqual(list(self.output.iterdir()), [])

    def test_duplicate_json_key_rejected(self):
        # 07. Duplicate keys cannot switch SHA or prompt after human review.
        self.request.write_text(
            '{"schema":"%s","schema":"bad"}' % module.REQUEST_SCHEMA,
            encoding="utf-8",
        )
        with self.assertRaisesRegex(ValueError, "DUPLICATE_JSON_KEY"):
            module.prepare(request_file=self.request, runner_file=self.runner,
                           lora_file=self.lora, output_dir=self.output)


    def test_core_batch_and_single_shot_reroll_use_frozen_kit(self):
        # 01. Real Core ZIP parser and existing frozen-kit checks, synthetic assets.
        from test_prepare_local_keyframe_batch import fixture, PACKAGE_ID
        from prepare_local_keyframe_batch import canonical_bytes
        _, _, _, package = fixture()
        package["stage_results"]["creative_brief.v1"]["output_profile_id"] = "video.vertical.v1"
        archive = self.root / "package.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr(f"{PACKAGE_ID}/creative-package.json", canonical_bytes(package))
        digest = _sha(archive.read_bytes())
        bindings = self.root / "bindings.json"
        mapping = {"schema": "picotoo.flux-board-reference-map.v1", "creative_package_sha256": digest,
                   "shots": {f"shot-{i}": self.value["references"] for i in range(1, 4)}}
        bindings.write_text(json.dumps(mapping), encoding="utf-8")
        def run(name, variant, shot=None):
            return module.prepare_package_batch(package_file=archive, package_sha=digest,
                bindings_file=bindings, runner_file=self.runner, lora_file=self.lora,
                output_dir=self.root / name, variant=variant, selected_shot=shot)
        batch = run("batch", 0)
        self.assertEqual([x["shot_id"] for x in batch["shots"]], ["shot-1", "shot-2", "shot-3"])
        self.assertEqual(len({x["seed"] for x in batch["shots"]}), 3)
        self.assertFalse(batch["production_authorized"])
        jobs = (self.root / "batch" / "flux_board_jobs.json").read_bytes()
        self.assertEqual(_sha(jobs), batch["runner_jobs_sha256"])
        self.assertEqual(len(json.loads(jobs)["jobs"]), 3)
        # 01a. Execution staging reuses exact source bytes and prepared refs.
        #      No GPU, legacy process, port or Windows lock is invoked in CI.
        from run_existing_flux_board_batch import stage_inputs
        stage = self.root / "execution"
        stage.mkdir()
        inputs = self.root / "comfy-input"
        inputs.mkdir()
        staged = stage_inputs(batch_dir=self.root / "batch", runner=self.runner,
                              stage=stage, comfy_input=inputs)
        self.assertEqual(staged, batch)
        self.assertEqual((stage / "run_flux_board.py").read_bytes(), self.runner.read_bytes())
        self.assertEqual((stage / "flux_board_jobs.json").read_bytes(), jobs)
        self.assertEqual((stage / "refs_real" / self.character.name).read_bytes(), self.character.read_bytes())
        # 02a. Reject differing pre-existing basename instead of overwriting it.
        (inputs / ("PTV2_" + self.character.name)).write_bytes(b"unrelated")
        denied = self.root / "execution-denied"
        denied.mkdir()
        with self.assertRaisesRegex(ValueError, "FLUX_DRAFT_COMFY_INPUT_COLLISION"):
            stage_inputs(batch_dir=self.root / "batch", runner=self.runner,
                         stage=denied, comfy_input=inputs)
        self.assertFalse((denied / "run_flux_board.py").exists())
        self.assertEqual((inputs / ("PTV2_" + self.character.name)).read_bytes(), b"unrelated")
        self.assertEqual(json.loads(jobs)["out"], batch["runner_output_directory"])
        for record in batch["shots"]:
            folder = self.root / "batch" / record["relative_directory"]
            raw = (folder / "flux_board_candidate_api_graph.json").read_bytes()
            self.assertEqual(_sha(raw), record["api_graph_sha256"])
            self.assertEqual(_sha(raw.rstrip(b"\n")), record["graph_canonical_sha256"])
            self.assertEqual(json.loads(raw)["4"]["inputs"]["text"],
                             f"mtai_dog, Opening state {record['order']}")
        reroll = run("reroll", 1, "shot-2")
        self.assertEqual(len(reroll["shots"]), 1)
        self.assertNotEqual(reroll["shots"][0]["seed"], batch["shots"][1]["seed"])
        before = (self.root / "batch" / "batch_manifest.json").read_bytes()
        with self.assertRaisesRegex(ValueError, "OUTPUT_DIR_MUST_BE_NEW"):
            run("batch", 1)
        self.assertEqual((self.root / "batch" / "batch_manifest.json").read_bytes(), before)
        del mapping["shots"]["shot-3"]
        bindings.write_text(json.dumps(mapping), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "CORE_SHOT_REFERENCES_MISSING"):
            run("missing", 0)
        self.assertFalse((self.root / "missing").exists())


    def test_explicit_draft_guidance_preserves_package_and_applies_exact_style_and_location(self):
        # Synthetic package only: the real private E01 ZIP stays on the device.
        from test_prepare_local_keyframe_batch import fixture, PACKAGE_ID
        from prepare_local_keyframe_batch import canonical_bytes
        from run_existing_flux_board_batch import stage_inputs

        _, _, _, package = fixture()
        stages = package["stage_results"]
        bible = stages["video_bible.v1"]
        motion_digest = "a" * 64
        source_location = "image right of the pet"
        bible.update(
            continuity_anchors=[f"fixed bowl position: {source_location}"],
            global_continuity_notes=[f"dynamic_motion_digest={motion_digest}"],
            camera_rules={"screen_direction": "LEFT_TO_RIGHT"},
        )
        bible["bible_digest"] = _sha(canonical_bytes({
            k: v for k, v in bible.items() if k != "bible_digest"
        }))
        stages["dynamic_story_review.v1"] = {
            "policy": "dynamic-pet-feeding-v1.0.0", "motion_digest": motion_digest,
        }
        kit = stages["keyframe_kit.v1"]
        kit["bible_digest"] = bible["bible_digest"]
        for frame in kit["keyframes"]:
            frame["still_prompt"] += f"; fixed bowl at {source_location}"
        kit["kit_digest"] = _sha(canonical_bytes({
            **{k: v for k, v in kit.items() if k != "bible_digest"}, "kit_digest": None,
        }))
        archive = self.root / "guided.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr(f"{PACKAGE_ID}/creative-package.json", canonical_bytes(package))
        frozen = archive.read_bytes()
        digest = _sha(frozen)
        style = self.runner.parent / "style.txt"
        style.write_bytes(b"Stylized 3D CGI, layered soft fur.\n")
        mapping = {
            "schema": "picotoo.flux-board-reference-map.v1",
            "creative_package_sha256": digest,
            "shots": {f"shot-{i}": self.value["references"] for i in range(1, 4)},
            "draft_guidance": {
                "schema": "picotoo.flux-draft-guidance.v1",
                "style": {"relative_path": "style.txt", "sha256": _sha(style.read_bytes())},
                "bowl_location": {
                    "motion_digest": motion_digest, "source": source_location, "frame_side": "RIGHT",
                },
            },
        }
        bindings = self.root / "guided-map.json"

        def prepare(name, variant=0, shot=None):
            bindings.write_text(json.dumps(mapping), encoding="utf-8")
            return module.prepare_package_batch(
                package_file=archive, package_sha=digest, bindings_file=bindings,
                runner_file=self.runner, lora_file=self.lora, output_dir=self.root / name,
                variant=variant, selected_shot=shot,
            )

        result = prepare("guided")
        self.assertEqual(archive.read_bytes(), frozen)
        self.assertFalse(result["production_authorized"])
        self.assertEqual(result["draft_guidance"]["style_sha256"], _sha(style.read_bytes()))
        self.assertFalse(result["draft_guidance"]["owner_approval_verified"])
        for row, frame in zip(result["shots"], kit["keyframes"], strict=True):
            graph = json.loads((self.root / "guided" / row["relative_directory"] /
                                "flux_board_candidate_api_graph.json").read_bytes())
            prompt = graph["4"]["inputs"]["text"]
            self.assertEqual(row["still_prompt_sha256"], _sha(frame["still_prompt"].encode()))
            self.assertEqual(row["applied_prompt_sha256"], _sha(prompt.encode()))
            self.assertIn("fixed floor position on frame right", prompt)
            self.assertIn("Stylized 3D CGI, layered soft fur.", prompt)
            self.assertNotIn(source_location, prompt)
            self.assertEqual("all four paws on the floor" in prompt, row["order"] == 3)

        # Single-shot rerolls retain the same guidance, with a distinct seed.
        reroll = prepare("guided-reroll", 1, "shot-3")
        self.assertEqual(reroll["draft_guidance"], result["draft_guidance"])
        self.assertEqual(reroll["shots"][0]["applied_prompt_sha256"],
                         result["shots"][2]["applied_prompt_sha256"])
        self.assertNotEqual(reroll["shots"][0]["seed"], result["shots"][2]["seed"])
        stage = self.root / "guided-exec"
        stage.mkdir()
        inputs = self.root / "guided-input"
        inputs.mkdir()
        self.assertEqual(stage_inputs(batch_dir=self.root / "guided", runner=self.runner,
                                     stage=stage, comfy_input=inputs), result)

        # Changed text bytes, a reversed camera side, or a stale motion digest
        # fail before publishing a partial batch or starting the runner.
        original = style.read_bytes()
        style.write_bytes(original + b"changed")
        with self.assertRaisesRegex(ValueError, "DRAFT_STYLE_SHA_MISMATCH"):
            prepare("bad-style")
        style.write_bytes(original)
        mapping["draft_guidance"]["bowl_location"]["frame_side"] = "LEFT"
        with self.assertRaisesRegex(ValueError, "DRAFT_BOWL_LOCATION_SCOPE_MISMATCH"):
            prepare("bad-side")
        mapping["draft_guidance"]["bowl_location"]["frame_side"] = "RIGHT"
        mapping["draft_guidance"]["bowl_location"]["motion_digest"] = "b" * 64
        with self.assertRaisesRegex(ValueError, "DRAFT_BOWL_LOCATION_SCOPE_MISMATCH"):
            prepare("bad-motion")
        self.assertEqual(archive.read_bytes(), frozen)
        for name in ("bad-style", "bad-side", "bad-motion"):
            self.assertFalse((self.root / name).exists())

    def test_style_pilot_two_weights_same_seed_and_separate_review_schema(self):
        # 01. One exploratory shot, real frozen-kit reader, synthetic assets.
        from test_prepare_local_keyframe_batch import fixture, PACKAGE_ID
        from prepare_local_keyframe_batch import canonical_bytes
        from run_existing_flux_board_batch import stage_inputs
        from collect_local_keyframe_outputs import collect_flux_batch
        from test_collect_local_keyframe_outputs import png

        _, _, _, package = fixture()
        archive = self.root / "style-source.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr(f"{PACKAGE_ID}/creative-package.json", canonical_bytes(package))
        frozen = archive.read_bytes()
        digest = _sha(frozen)
        style = self.root / "style.txt"
        style.write_bytes(b"Original stylized proportions and surface treatment.")
        ref = self.root / "refs" / "pilot_style_ref.png"
        ref.write_bytes(b"synthetic private research reference")
        mapping = {
            "schema": module.STYLE_PILOT_MAP,
            "creative_package_sha256": digest,
            "shots": {"shot-1": [*self.value["references"], {
                "role": "style_reference", "relative_path": "refs/pilot_style_ref.png",
                "sha256": _sha(ref.read_bytes()),
            }]},
            "draft_guidance": {
                "schema": "picotoo.flux-draft-guidance.v1",
                "style": {"relative_path": "style.txt", "sha256": _sha(style.read_bytes())},
            },
            "target_reference_source": "operator-selected synthetic research fixture",
        }
        mapfile = self.root / "pilot-map.json"

        def prepare(name, variant, pilot=True):
            mapfile.write_text(json.dumps(mapping), encoding="utf-8")
            return module.prepare_package_batch(
                package_file=archive, package_sha=digest, bindings_file=mapfile,
                runner_file=self.runner, lora_file=self.lora, output_dir=self.root / name,
                variant=variant, selected_shot="shot-1", style_pilot=pilot,
            )

        with self.assertRaisesRegex(ValueError, "CORE_REFERENCE_MAP_INVALID"):
            prepare("legacy-denied", 9000, False)
        with self.assertRaisesRegex(ValueError, "STYLE_PILOT_SCOPE_INVALID"):
            prepare("wrong-variant", 0)
        a, b = prepare("pilot-a", 9000), prepare("pilot-b", 9001)
        self.assertEqual(a["shots"][0]["seed"], b["shots"][0]["seed"])
        self.assertEqual(a["shots"][0]["applied_prompt_sha256"], b["shots"][0]["applied_prompt_sha256"])
        self.assertEqual(archive.read_bytes(), frozen)
        self.assertNotEqual(a["runner_output_directory"], b["runner_output_directory"])
        for name, batch, strength in (("pilot-a", a, 0.0), ("pilot-b", b, 0.35)):
            prepared = self.root / name
            shot = batch["shots"][0]
            graph = json.loads((prepared / "shot-01" / "flux_board_candidate_api_graph.json").read_bytes())
            self.assertEqual(graph["6"]["inputs"]["strength_model"], strength)
            self.assertEqual(graph["120"]["inputs"]["image"], "PTV2_pilot_style_ref.png")
            self.assertIn("artistic treatment only", graph["4"]["inputs"]["text"])
            self.assertNotIn("mtai_dog", graph["4"]["inputs"]["text"].lower())
            self.assertFalse(batch["production_authorized"])
            stage = self.root / (name + "-stage")
            stage.mkdir()
            inputs = self.root / (name + "-inputs")
            inputs.mkdir()
            self.assertEqual(stage_inputs(batch_dir=prepared, runner=self.runner,
                                         stage=stage, comfy_input=inputs), batch)
            out = self.root / (name + "-output")
            out.mkdir()
            (out / "frame.png").write_bytes(png(832, 480))
            prompt_id = "00000000-0000-4000-8000-000000000002"
            history = {prompt_id: {
                "status": {"status_str": "success", "completed": True},
                "prompt": [0, prompt_id, graph, {}, ["27"]],
                "outputs": {"27": {"images": [{"filename": "frame.png", "subfolder": "", "type": "output"}]}},
            }}
            result = collect_flux_batch(prepared, history, out)
            self.assertEqual(result["schema"], "picotoo.flux-style-pilot-result.v1")
            self.assertEqual(result["style_pilot"]["lora_strength"], strength)
            self.assertFalse(result["reference_approved"])

        # 02. Research references are never silently added to old maps.
        mapping["schema"] = "picotoo.flux-board-reference-map.v1"
        mapping.pop("target_reference_source")
        with self.assertRaisesRegex(ValueError, "REFERENCE_ROLE_INVALID"):
            prepare("old-map-extra-style", 0, False)
        self.assertFalse((self.root / "old-map-extra-style").exists())

    def test_independent_character_master_does_not_inherit_scene_or_approval(self):
        # 01. Use the same synthetic builder and real PNG evidence reader.
        from run_existing_flux_board_batch import stage_inputs, collect_character_batch
        from collect_local_keyframe_outputs import collect_flux_batch
        from prepare_local_keyframe_batch import canonical_bytes
        from test_collect_local_keyframe_outputs import png
        import struct
        import zlib

        style = self.root / "refs" / "character_style.png"
        style.write_bytes(b"synthetic artistic reference")
        refs = [self.value["references"][0], {
            "role": "style_reference", "relative_path": "refs/character_style.png",
            "sha256": _sha(style.read_bytes()),
        }]
        request = {"schema": module.CHARACTER_REQUEST_SCHEMA, "references": refs,
                   "target_reference_source": "synthetic test frame"}
        self.request.write_text(json.dumps(request), encoding="utf-8")
        before = self.request.read_bytes()
        batch_dir = self.root / "character-preview"

        def prepare(out):
            return module.prepare_character_batch(request_file=self.request, runner_file=self.runner,
                                                  lora_file=self.lora, output_dir=out)

        batch = prepare(batch_dir)
        self.assertEqual(batch["schema"], module.CHARACTER_BATCH_SCHEMA)
        self.assertNotIn("creative_package_sha256", batch)
        self.assertEqual(self.request.read_bytes(), before)
        folder = batch_dir / "character"
        graph = json.loads((folder / "flux_board_candidate_api_graph.json").read_bytes())
        self.assertEqual(graph["6"]["inputs"]["strength_model"], 0.35)
        self.assertEqual(graph["4"]["inputs"]["text"], module.CHARACTER_PROMPT)
        self.assertNotIn("mtai_dog", graph["4"]["inputs"]["text"])
        self.assertEqual(graph["100"]["inputs"]["image"], "PTV2_synthetic_C8B.png")
        self.assertEqual(graph["110"]["inputs"]["image"], "PTV2_character_style.png")
        self.assertNotIn("120", graph)
        stage, inputs, out = (self.root / name for name in ("stage-character", "inputs-character", "out-character"))
        for directory in (stage, inputs, out):
            directory.mkdir()
        self.assertEqual(stage_inputs(batch_dir=batch_dir, runner=self.runner,
                                     stage=stage, comfy_input=inputs), batch)
        # 02. Check the same actual embedded graph binding used in S01.
        for index, ref in enumerate(refs):
            graph[str(100 + index * 10)]["is_changed"] = [ref["sha256"]]
        meta = b"prompt\x00" + canonical_bytes(graph)
        chunk = (struct.pack(">I", len(meta)) + b"tEXt" + meta
                 + struct.pack(">I", zlib.crc32(b"tEXt" + meta) & 0xffffffff))
        plain = png(832, 480)
        output = out / batch["shots"][0]["runner_output_filename"]
        output.write_bytes(plain[:-12] + chunk + plain[-12:])
        receipt = collect_character_batch(batch_dir, out, batch)
        self.assertEqual(receipt["schema"], "picotoo.flux-character-master-result.v1")
        self.assertFalse(receipt["reference_approved"])
        self.assertTrue(receipt["embedded_prompt_graph_verified"])
        with self.assertRaises(ValueError):
            collect_flux_batch(batch_dir, None, out)
        # 03. Reject an attempted scene or arbitrary prompt in this mode.
        request["references"] = [refs[0], self.value["references"][1]]
        self.request.write_text(json.dumps(request), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "REFERENCE_ORDER_INVALID"):
            prepare(self.root / "bad-character")
        request["prompt"] = "unreviewed prompt"
        self.request.write_text(json.dumps(request), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "CHARACTER_MASTER_REQUEST_INVALID"):
            prepare(self.root / "bad-prompt")

    def test_style_first_omits_old_master_and_lora_entirely(self):
        # 01. Same pinned-builder seam; one selected visual reference only.
        from run_existing_flux_board_batch import stage_inputs, collect_character_batch
        from prepare_local_keyframe_batch import canonical_bytes
        from test_collect_local_keyframe_outputs import png
        import struct
        import zlib
        style = self.root / "refs" / "style_first.png"
        style.write_bytes(b"synthetic selected style frame")
        digest = _sha(style.read_bytes())
        request = {"schema": module.STYLE_FIRST_REQUEST_SCHEMA,
                   "references": [{"role": "style_reference", "relative_path": "refs/style_first.png",
                                   "sha256": digest}],
                   "target_reference_source": "synthetic style source"}
        self.request.write_text(json.dumps(request), encoding="utf-8")
        preview = self.root / "style-first-preview"
        with patch.object(module, "STYLE_FIRST_REFERENCE_SHA256", digest):
            batch = module.prepare_character_batch(request_file=self.request, runner_file=self.runner,
                                                    lora_file=self.lora, output_dir=preview)
            folder = preview / "character"
            graph = json.loads((folder / "flux_board_candidate_api_graph.json").read_bytes())
            handoff = json.loads((folder / "flux_board_handoff_manifest.json").read_bytes())
            job = json.loads((preview / "flux_board_jobs.json").read_bytes())["jobs"][0]
            self.assertTrue(batch["style_first"])
            self.assertNotIn("lora", job)
            self.assertNotIn("6", graph)
            self.assertEqual(graph["24"]["inputs"]["model"], ["1", 0])
            self.assertEqual(graph["4"]["inputs"]["text"], module.STYLE_FIRST_PROMPT)
            self.assertEqual(graph["100"]["inputs"]["image"], "PTV2_style_first.png")
            self.assertNotIn("110", graph)
            self.assertIsNone(handoff["character_master_sha256"])
            self.assertIsNone(handoff["lora_v2_sha256"])
            stage, inputs, out = (self.root / name for name in ("sf-stage", "sf-inputs", "sf-out"))
            for directory in (stage, inputs, out):
                directory.mkdir()
            stage_inputs(batch_dir=preview, runner=self.runner, stage=stage, comfy_input=inputs)
            # 02. Exact embedded graph verification still applies.
            meta = b"prompt\x00" + canonical_bytes(graph)
            chunk = (struct.pack(">I", len(meta)) + b"tEXt" + meta
                     + struct.pack(">I", zlib.crc32(b"tEXt" + meta) & 0xffffffff))
            plain = png(832, 480)
            (out / batch["shots"][0]["runner_output_filename"]).write_bytes(plain[:-12] + chunk + plain[-12:])
            receipt = collect_character_batch(preview, out, batch)
            self.assertTrue(receipt["style_first"])
            self.assertFalse(receipt["reference_approved"])
            # 03. Old MASTER cannot be mislabeled as a style reference.
            request["references"][0] = {**self.value["references"][0], "role": "style_reference"}
            self.request.write_text(json.dumps(request), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "STYLE_FIRST_REFERENCE_MISMATCH"):
                module.prepare_character_batch(request_file=self.request, runner_file=self.runner,
                                                lora_file=self.lora, output_dir=self.root / "bad-style-first")

    def test_landscape_frozen_kit_prepares_and_collects_exact_draft_geometry(self):
        # 01. Use the existing signed-package reader and draft-only boundary.
        #     Landscape is explicit source intent, never a portrait conversion.
        from test_prepare_local_keyframe_batch import fixture, PACKAGE_ID
        from test_collect_local_keyframe_outputs import png
        from collect_local_keyframe_outputs import collect_flux_batch
        from prepare_local_keyframe_batch import canonical_bytes
        _, _, _, package = fixture()
        package["stage_results"]["creative_brief.v1"]["output_profile_id"] = "video.landscape.v1"
        archive = self.root / "landscape.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr(f"{PACKAGE_ID}/creative-package.json", canonical_bytes(package))
        digest = _sha(archive.read_bytes())
        # 02. Preserve the three reference roles and pinned original LoRA.
        prop = self.root / "refs" / "synthetic_bowl.png"
        prop.write_bytes(b"synthetic-prop")
        refs = [*self.value["references"], {
            "role": "prop", "relative_path": "refs/synthetic_bowl.png",
            "sha256": _sha(prop.read_bytes()),
        }]
        bindings = self.root / "landscape-map.json"
        bindings.write_text(json.dumps({
            "schema": "picotoo.flux-board-reference-map.v1",
            "creative_package_sha256": digest,
            "shots": {"shot-2": refs},
        }), encoding="utf-8")
        batch = self.root / "landscape-batch"
        report = module.prepare_package_batch(
            package_file=archive, package_sha=digest, bindings_file=bindings,
            runner_file=self.runner, lora_file=self.lora, output_dir=batch,
            variant=0, selected_shot="shot-2",
        )
        self.assertFalse(report["production_authorized"])
        self.assertFalse(report["owner_approved"])
        self.assertEqual(report["gpu_post"], 0)
        shot = batch / "shot-02"
        graph = json.loads((shot / "flux_board_candidate_api_graph.json").read_bytes())
        handoff = json.loads((shot / "flux_board_handoff_manifest.json").read_bytes())
        self.assertEqual(handoff["source_output_profile"], "video.landscape.v1")
        self.assertEqual(handoff["draft_still_profile"], "flux2.still.832x480.v1")
        for node in ("20", "21"):
            self.assertEqual(graph[node]["inputs"]["width"], 832)
            self.assertEqual(graph[node]["inputs"]["height"], 480)
        self.assertEqual(graph["120"]["inputs"]["image"], "PTV2_synthetic_bowl.png")
        self.assertEqual(graph["6"]["inputs"]["strength_model"], 0.9)
        # 03. Collection must enforce matching dimensions without weakening
        #     the existing portrait acceptance or granting production rights.
        output = self.root / "landscape-output"
        output.mkdir()
        image = output / "frame.png"
        image.write_bytes(png(832, 480))
        prompt_id = "00000000-0000-4000-8000-000000000002"
        history = {prompt_id: {
            "status": {"status_str": "success", "completed": True},
            "prompt": [1, prompt_id, graph], "outputs": {"27": {"images": [
                {"type": "output", "subfolder": "", "filename": image.name}
            ]}},
        }}
        receipt = collect_flux_batch(batch, history, output)
        self.assertEqual(receipt["source_output_profile"], "video.landscape.v1")
        self.assertEqual(receipt["renderer"], "flux2.still.832x480.v1")
        self.assertFalse(receipt["reference_approved"])
        self.assertEqual(receipt["gpu_post"], 0)
        image.write_bytes(png(864, 1536))
        with self.assertRaisesRegex(ValueError, "FLUX_CANDIDATE_OUTPUT_MISMATCH"):
            collect_flux_batch(batch, history, output)
        # 04. Actual runner collection has no retained history; exact embedded
        #     prompt including verified LoadImage markers must still match.
        import struct
        import zlib
        report_file = batch / "batch_manifest.json"
        raw_report = report_file.read_bytes()
        copied = output / json.loads(raw_report)["shots"][0]["runner_output_filename"]
        for index, ref in enumerate(refs):
            graph[str(100 + 10 * index)]["is_changed"] = [ref["sha256"]]
        meta = b"prompt\x00" + canonical_bytes(graph)
        chunk = (struct.pack(">I", len(meta)) + b"tEXt" + meta
                 + struct.pack(">I", zlib.crc32(b"tEXt" + meta) & 0xffffffff))
        plain = png(832, 480)
        copied.write_bytes(plain[:-12] + chunk + plain[-12:])
        receipt = collect_flux_batch(batch, None, output)
        self.assertIsNone(receipt["shots"][0]["prompt_id"])
        self.assertEqual(receipt["renderer"], "flux2.still.832x480.v1")
        self.assertTrue(receipt["shots"][0]["candidates"][0]["embedded_prompt_graph_verified"])
        plain = png(864, 1536)
        copied.write_bytes(plain[:-12] + chunk + plain[-12:])
        with self.assertRaisesRegex(ValueError, "FLUX_CANDIDATE_EMBEDDED_GRAPH_MISMATCH"):
            collect_flux_batch(batch, None, output)
        # 05. An altered profile must not reinterpret a frozen landscape graph.
        report_value = json.loads(raw_report)
        report_value["source_output_profile"] = "video.vertical.v1"
        report_file.write_text(json.dumps(report_value), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "FLUX_CANDIDATE_HANDOFF_MISMATCH"):
            collect_flux_batch(batch, history, output)

    def test_flux_output_collection_reuses_real_history_and_png_checks(self):
        # 01. Reuse the existing synthetic builder and Core Kit fixture.
        from test_prepare_local_keyframe_batch import fixture, PACKAGE_ID
        from test_collect_local_keyframe_outputs import png
        from collect_local_keyframe_outputs import collect_flux_batch
        from prepare_local_keyframe_batch import canonical_bytes
        _, _, _, package = fixture()
        package["stage_results"]["creative_brief.v1"]["output_profile_id"] = "video.vertical.v1"
        archive = self.root / "source.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr(f"{PACKAGE_ID}/creative-package.json", canonical_bytes(package))
        digest = _sha(archive.read_bytes())
        bindings = self.root / "map.json"
        bindings.write_text(json.dumps({"schema": "picotoo.flux-board-reference-map.v1",
            "creative_package_sha256": digest, "shots": {"shot-2": self.value["references"]}}))
        batch = self.root / "reroll-2"
        module.prepare_package_batch(package_file=archive, package_sha=digest, bindings_file=bindings,
            runner_file=self.runner, lora_file=self.lora, output_dir=batch, variant=4, selected_shot="shot-2")
        output = self.root / "comfy-out"
        output.mkdir()
        (output / "frame.png").write_bytes(png(864, 1536))
        graph = json.loads((batch / "shot-02" / "flux_board_candidate_api_graph.json").read_bytes())
        prompt_id = "00000000-0000-4000-8000-000000000002"
        entry = {"status": {"status_str": "success", "completed": True},
                 "prompt": [1, prompt_id, graph], "outputs": {"27": {"images": [
                     {"type": "output", "subfolder": "", "filename": "frame.png"}]}}}
        result = collect_flux_batch(batch, {prompt_id: entry}, output)
        self.assertEqual(result["selected_shot"], "shot-2")
        self.assertEqual(result["shots"][0]["order"], 2)
        self.assertEqual(result["shots"][0]["candidates"][0]["sha256"], _sha((output / "frame.png").read_bytes()))
        self.assertFalse(result["reference_approved"])
        self.assertEqual(result["gpu_post"], 0)
        # 02. The original runner shuts down Comfy; copied PNG retains exact
        #     embedded API graph. No fabricated history or prompt ID.
        import struct
        import zlib
        meta = b"prompt\x00" + canonical_bytes(graph)
        chunk = struct.pack(">I", len(meta)) + b"tEXt" + meta + struct.pack(">I", zlib.crc32(b"tEXt" + meta) & 0xffffffff)
        plain = png(864, 1536)
        prepared = json.loads((batch / "batch_manifest.json").read_bytes())
        copied = output / prepared["shots"][0]["runner_output_filename"]
        copied.write_bytes(plain[:-12] + chunk + plain[-12:])
        embedded = collect_flux_batch(batch, None, output)
        self.assertEqual(embedded["history_provenance"], "PNG_EMBEDDED_NO_HISTORY")
        self.assertFalse(embedded["comfy_history_success_verified"])
        self.assertIsNone(embedded["shots"][0]["prompt_id"])
        self.assertTrue(embedded["shots"][0]["candidates"][0]["embedded_prompt_graph_verified"])
        with self.assertRaisesRegex(ValueError, "FLUX_CANDIDATE_HISTORY_MISSING_OR_AMBIGUOUS"):
            collect_flux_batch(batch, {}, output)
        (output / "frame.png").write_bytes(png(720, 1280))
        with self.assertRaisesRegex(ValueError, "FLUX_CANDIDATE_OUTPUT_MISMATCH"):
            collect_flux_batch(batch, {prompt_id: entry}, output)


    def test_embedded_graph_accepts_only_exact_comfy_load_image_input_hashes(self):
        # 01. ComfyUI 0.45.x writes each LoadImage IS_CHANGED result (the
        #     staged input file SHA-256) back into the embedded prompt. Only
        #     the exact handoff reference hash for that exact node is allowed.
        import struct
        import zlib
        from test_prepare_local_keyframe_batch import fixture, PACKAGE_ID
        from test_collect_local_keyframe_outputs import png
        from collect_local_keyframe_outputs import collect_flux_batch
        from prepare_local_keyframe_batch import canonical_bytes
        _, _, _, package = fixture()
        package["stage_results"]["creative_brief.v1"]["output_profile_id"] = "video.vertical.v1"
        archive = self.root / "source.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr(f"{PACKAGE_ID}/creative-package.json", canonical_bytes(package))
        digest = _sha(archive.read_bytes())
        bindings = self.root / "map.json"
        bindings.write_text(json.dumps({"schema": "picotoo.flux-board-reference-map.v1",
            "creative_package_sha256": digest, "shots": {"shot-2": self.value["references"]}}))
        batch = self.root / "reroll-2"
        module.prepare_package_batch(package_file=archive, package_sha=digest, bindings_file=bindings,
            runner_file=self.runner, lora_file=self.lora, output_dir=batch, variant=4, selected_shot="shot-2")
        output = self.root / "comfy-out"
        output.mkdir()
        prepared = json.loads((batch / "batch_manifest.json").read_bytes())
        copied = output / prepared["shots"][0]["runner_output_filename"]
        character, scene = (ref["sha256"] for ref in self.value["references"])

        def write_embedded(mutate) -> None:
            graph = json.loads((batch / "shot-02" / "flux_board_candidate_api_graph.json").read_bytes())
            mutate(graph)
            meta = b"prompt\x00" + canonical_bytes(graph)
            chunk = (struct.pack(">I", len(meta)) + b"tEXt" + meta
                     + struct.pack(">I", zlib.crc32(b"tEXt" + meta) & 0xffffffff))
            plain = png(864, 1536)
            copied.write_bytes(plain[:-12] + chunk + plain[-12:])

        def exact(graph):
            graph["100"]["is_changed"] = [character]
            graph["110"]["is_changed"] = [scene]
        write_embedded(exact)
        result = collect_flux_batch(batch, None, output)
        self.assertTrue(result["shots"][0]["candidates"][0]["embedded_prompt_graph_verified"])
        self.assertEqual(result["shots"][0]["candidates"][0]["sha256"], _sha(copied.read_bytes()))

        def swapped(graph):
            graph["100"]["is_changed"] = [scene]
            graph["110"]["is_changed"] = [character]

        def foreign(graph):
            graph["100"]["is_changed"] = ["f" * 64]

        def not_load_image(graph):
            graph["23"]["is_changed"] = [character]

        def scalar(graph):
            graph["100"]["is_changed"] = character

        def other_change(graph):
            exact(graph)
            graph["23"]["inputs"]["noise_seed"] = 1

        for mutate in (swapped, foreign, not_load_image, scalar, other_change):
            with self.subTest(mutate.__name__):
                write_embedded(mutate)
                with self.assertRaisesRegex(ValueError, "FLUX_CANDIDATE_EMBEDDED_GRAPH_MISMATCH"):
                    collect_flux_batch(batch, None, output)


    def test_reusable_binding_is_exact_and_does_not_require_per_package_map(self):
        # 01. Synthetic sealed Bible and Kit with explicit pet identity/scene.
        #     Same catalog may be reused across different Creative ZIPs.
        from test_prepare_local_keyframe_batch import fixture, PACKAGE_ID
        from prepare_local_keyframe_batch import canonical_bytes
        _, _, _, package = fixture()
        stages = package["stage_results"]
        stages["creative_brief.v1"]["output_profile_id"] = "video.vertical.v1"
        subject = {"subject_id": "maotai", "kind": "PET", "species": "dog",
                   "identity_phrase": "one synthetic malamute"}
        scene = {"scene_id": "room", "environment_phrase": "wooden table",
                 "lighting_phrase": "warm light", "palette": ["brown"]}
        bible = {"schema_version": "video_bible.v1", "subject": subject,
                 "product": None, "scenes": [scene],
                 "shots": [{"shot_id": f"shot-{i}", "order": i, "scene_id": "room",
                            "featured": ["SUBJECT"]} for i in range(1, 4)]}
        kit = stages["keyframe_kit.v1"]
        catalog = self.root / "reusable-bindings.json"
        catalog.write_text(json.dumps({
            "schema": "picotoo.flux-reusable-draft-bindings.v1", "subject": subject,
            "character_master": self.value["references"][0],
            "scenes": [{"scene": scene, "references": [self.value["references"][1]]}],
        }), encoding="utf-8")

        def archive(name):
            # 02. Reseal fixture after an intentional story mutation.
            bible["bible_digest"] = _sha(canonical_bytes(
                {k: v for k, v in bible.items() if k != "bible_digest"}))
            stages["video_bible.v1"] = bible
            kit["bible_digest"] = bible["bible_digest"]
            kit["kit_digest"] = _sha(canonical_bytes(
                {**{k: v for k, v in kit.items() if k != "bible_digest"}, "kit_digest": None}))
            path = self.root / name
            with zipfile.ZipFile(path, "w") as z:
                z.writestr(f"{PACKAGE_ID}/creative-package.json", canonical_bytes(package))
            return path, _sha(path.read_bytes())

        first, digest = archive("first.zip")
        mapping = module.resolve_reusable_bindings(first, digest, catalog)
        self.assertEqual(list(mapping["shots"]), ["shot-1", "shot-2", "shot-3"])
        self.assertEqual(mapping["shots"]["shot-2"], self.value["references"])
        kit["keyframes"][1]["still_prompt"] = "A new frozen opening state"
        second, changed = archive("second.zip")
        self.assertNotEqual(changed, digest)
        reroll = module.resolve_reusable_bindings(second, changed, catalog, "shot-2")
        self.assertEqual(reroll["shots"], {"shot-2": self.value["references"]})
        self.assertEqual(reroll["creative_package_sha256"], changed)
        # 03. Same scene ID is not proof of unchanged scene or lighting.
        bible["scenes"] = [{**scene, "lighting_phrase": "blue light"}]
        wrong, wrong_sha = archive("changed-scene.zip")
        with self.assertRaisesRegex(ValueError, "REUSABLE_SCENE_BINDING_MISSING_OR_AMBIGUOUS"):
            module.resolve_reusable_bindings(wrong, wrong_sha, catalog)
        bible["scenes"] = [scene]
        bible["subject"] = {**subject, "subject_id": "other"}
        wrong, wrong_sha = archive("changed-subject.zip")
        with self.assertRaisesRegex(ValueError, "REUSABLE_SUBJECT_OR_PRODUCT_MISMATCH"):
            module.resolve_reusable_bindings(wrong, wrong_sha, catalog)


class RunnerInstallationPathTests(unittest.TestCase):
    """P0-A: ComfyUI/Python paths come from the SHA-pinned historical runner only."""

    RUNNER = (
        '# PicotooPet static keyframe board V2\n'
        'from pathlib import Path\n'
        'COMFY = Path(r"D:\\opc in D\\AI\\ComfyUI\\ComfyUI")\n'
        'PY = Path(r"D:\\opc in D\\AI\\ComfyUI\\standalone-env\\python.exe")\n'
        'PORT = 8190\n'
    )

    def test_paths_are_parsed_from_the_verified_runner_not_constants(self):
        import run_existing_flux_board_batch as batch

        self.assertFalse(hasattr(batch, "COMFY"), "no second hard-coded ComfyUI root")
        self.assertFalse(hasattr(batch, "PYTHON"), "no second hard-coded Python path")
        comfy, python = batch.runner_installation_paths(self.RUNNER.encode("utf-8"))
        self.assertEqual(str(comfy), r"D:\opc in D\AI\ComfyUI\ComfyUI")
        self.assertEqual(str(python), r"D:\opc in D\AI\ComfyUI\standalone-env\python.exe")

    def test_ambiguous_missing_or_relative_runner_paths_fail_closed(self):
        import run_existing_flux_board_batch as batch

        for source in (
            self.RUNNER.replace('COMFY = ', 'X = '),
            self.RUNNER + 'COMFY = Path(r"E:\\other")\n',
            self.RUNNER.replace('D:\\opc in D\\AI\\ComfyUI\\standalone-env', 'relative\\env'),
        ):
            with self.assertRaisesRegex(ValueError, "FLUX_DRAFT_RUNNER_PATHS_INVALID"):
                batch.runner_installation_paths(source.encode("utf-8"))

    def test_windows_desktop_pins_the_same_runner_and_lora_digests(self):
        cs = (SCRIPT.parents[1] / "windows/desktop/src/PicotooPet.Desktop/Services/FluxRunnerInstallation.cs").read_text(
            encoding="utf-8")
        self.assertIn(f'PinnedRunnerSha256 = "{module.RUNNER_SHA256}"', cs)
        self.assertIn(f'LoraV2Sha256 = "{module.LORA_V2_SHA256}"', cs)
        execution = (SCRIPT.parents[1] / "windows/desktop/src/PicotooPet.Desktop/Services/FluxDraftExecution.cs").read_text(
            encoding="utf-8")
        self.assertNotIn(r"D:\opc in D", execution, "no machine path hard-coded in the desktop executor")
