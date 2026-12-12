"""CPU-only tests for the bounded local Qwen asset editing route."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile
import zlib

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import run_local_qwen_asset_edit as edit
from recover_comfy_keyframe_workflow import canonical_bytes
from test_collect_local_keyframe_outputs import png


class LocalQwenAssetEditTests(unittest.TestCase):
    def setUp(self):
        # 01. Synthetic archive; no user asset, real model or Comfy server.
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.asset = self.root / "source.png"
        self.asset.write_bytes(png(832, 480))
        self.request = self.root / "request.json"
        self.spec = {
            "schema": edit.REQUEST_SCHEMA, "style_profile": "SHORTFORM_SOFT_CGI",
            "asset_role": "character", "asset_sha256": edit._sha(self.asset.read_bytes()),
            "prompt": "Preserve identity; soften only the rendering treatment.", "seed": 27183,
        }
        self.request.write_bytes(canonical_bytes(self.spec))
        self.archive = self.root / "template.zip"
        self.graph = {
            "1": {"class_type": "UNETLoader", "inputs": {"unet_name": "qwen.safetensors"}},
            "2": {"class_type": "CLIPLoader", "inputs": {"clip_name": "clip.safetensors"}},
            "3": {"class_type": "VAELoader", "inputs": {"vae_name": "vae.safetensors"}},
            "4": {"class_type": "TextEncodeQwenImageEditPlus", "inputs": {
                "prompt": "old style", "clip": ["2", 0], "image1": ["10", 0]}},
            "5": {"class_type": "TextEncodeQwenImageEditPlus", "inputs": {
                "prompt": "old negative", "clip": ["2", 0], "image1": ["10", 0]}},
            "10": {"class_type": "LoadImage", "inputs": {"image": "old.png"}},
            "11": {"class_type": "VAEEncode", "inputs": {"pixels": ["10", 0], "vae": ["3", 0]}},
            "20": {"class_type": "KSampler", "inputs": {
                "model": ["1", 0], "positive": ["4", 0], "negative": ["5", 0],
                "latent_image": ["11", 0], "steps": 4, "cfg": 1.0, "denoise": 1.0,
                "sampler_name": "euler", "scheduler": "simple", "seed": 27183}},
            "21": {"class_type": "VAEDecode", "inputs": {"samples": ["20", 0], "vae": ["3", 0]}},
            "22": {"class_type": "SaveImage", "inputs": {
                "images": ["21", 0], "filename_prefix": "PicotooPet_Research/old"}},
        }
        self.write_template()

    def write_template(self):
        graph_raw = canonical_bytes(self.graph)
        models = [{"path": name + ".safetensors", "sha256": hashlib.sha256(name.encode()).hexdigest()}
                  for name in ("qwen", "clip", "vae")]
        with zipfile.ZipFile(self.archive, "w") as z:
            z.writestr("workflows/A_27183.json", graph_raw)
            z.writestr("tasks/A_27183.json", canonical_bytes({
                "task_id": "A_27183", "workflow_sha256": edit._sha(graph_raw)}))
            z.writestr("MODEL_IDENTITIES.json", canonical_bytes(models))

    def build(self):
        with patch.object(edit, "TEMPLATE_SHA256", edit._sha(self.archive.read_bytes())):
            return edit.build_preview(template=self.archive, request=self.request, asset=self.asset)

    def test_edit_changes_only_five_fields_and_collects_independent_result(self):
        # 02. Preserve every existing model selector, link and sampler setting.
        old_bytes = self.archive.read_bytes()
        preview, graph, source = self.build()
        expected = json.loads(canonical_bytes(self.graph))
        expected["4"]["inputs"]["prompt"] = self.spec["prompt"]
        expected["5"]["inputs"]["prompt"] = ""
        expected["10"]["inputs"]["image"] = preview["input_name"]
        expected["20"]["inputs"]["seed"] = self.spec["seed"]
        expected["22"]["inputs"]["filename_prefix"] = preview["output_subfolder"] + "/candidate"
        self.assertEqual(graph, expected)
        self.assertEqual(self.archive.read_bytes(), old_bytes)
        self.assertEqual(source, self.asset.read_bytes())
        self.assertFalse(preview["production_authorized"])
        self.assertEqual(preview["gpu_post"], 0)

        # 03. Actual collector requires the exact history and PNG graph, not
        #     just a file with a matching name or a successful status.
        root = self.root / "comfy-output"
        folder = root / preview["output_subfolder"]
        folder.mkdir(parents=True)
        filename = "candidate_00001_.png"
        graph["10"]["is_changed"] = [preview["source_sha256"]]
        meta = b"prompt\x00" + canonical_bytes(graph)
        chunk = (struct.pack(">I", len(meta)) + b"tEXt" + meta
                 + struct.pack(">I", zlib.crc32(b"tEXt" + meta) & 0xffffffff))
        plain = png(832, 480)
        (folder / filename).write_bytes(plain[:-12] + chunk + plain[-12:])
        pid = "00000000-0000-4000-8000-000000000002"
        history = {pid: {"status": {"status_str": "success", "completed": True},
                         "prompt": [0, pid, graph],
                         "outputs": {"22": {"images": [{"filename": filename, "type": "output",
                                                        "subfolder": preview["output_subfolder"]}]}}}}
        receipt, data = edit.collect(preview, history, pid, root)
        self.assertEqual(receipt["output_sha256"], edit._sha(data))
        self.assertFalse(receipt["reference_approved"])
        # 03a. Windows reports backslashes. Accept only separator normalization,
        #      never a different or traversing output folder.
        item = history[pid]["outputs"]["22"]["images"][0]
        item["subfolder"] = preview["output_subfolder"].replace("/", "\\")
        self.assertEqual(edit.collect(preview, history, pid, root)[0], receipt)
        item["subfolder"] = preview["output_subfolder"] + "/../other"
        with self.assertRaisesRegex(ValueError, "OUTPUT_SCOPE_MISMATCH"):
            edit.collect(preview, history, pid, root)
        item["subfolder"] = preview["output_subfolder"]
        graph["10"]["is_changed"] = ["0" * 64]
        with self.assertRaises(ValueError):
            edit.collect(preview, history, pid, root)

    def test_rejects_unknown_template_source_and_arbitrary_nodes(self):
        # 04. No arbitrary graph execution or second image hidden in a request.
        with self.assertRaisesRegex(ValueError, "TEMPLATE_SHA_MISMATCH"):
            edit.build_preview(template=self.archive, request=self.request, asset=self.asset)
        self.spec["asset_sha256"] = "0" * 64
        self.request.write_bytes(canonical_bytes(self.spec))
        with self.assertRaisesRegex(ValueError, "ASSET_SHA_MISMATCH"):
            self.build()
        self.spec["asset_sha256"] = edit._sha(self.asset.read_bytes())
        self.request.write_bytes(canonical_bytes(self.spec))
        self.graph["99"] = {"class_type": "ExternalApi", "inputs": {}}
        self.write_template()
        with self.assertRaisesRegex(ValueError, "NODE_NOT_ALLOWED"):
            self.build()
        self.graph["99"] = {"class_type": "LoadImage", "inputs": {"image": "second.png"}}
        self.write_template()
        with self.assertRaisesRegex(ValueError, "NOT_SINGLE_IMAGE"):
            self.build()

    def test_recover_existing_keeps_marker_on_mismatch_then_archives_exact_evidence(self):
        # 06. Simulate the real failed-collector layout, not a new inference.
        #     Locks are mocked for portable CPU tests; no Windows handle claim.
        import io
        from contextlib import contextmanager

        preview, graph, _ = self.build()
        # The template digest is patched consistently with the synthetic ZIP.
        template_sha = edit._sha(self.archive.read_bytes())
        preview_sha = edit._sha(canonical_bytes(preview))
        local = self.root / "local"
        journal = local / "PicotooPetV2" / "MediaWorker" / "v1"
        journal.mkdir(parents=True)
        gate = journal / "three-shot-acceptance.json"
        gate.write_bytes(canonical_bytes({"schema_version": "1.0", "mode": "hold"}))
        Path(str(gate) + ".armed").write_bytes(b"armed")
        marker = journal / "flux-draft-in-progress.json"
        marker_raw = canonical_bytes({
            "schema": "picotoo.flux-draft-in-progress.v1",
            "batch_sha256": preview_sha, "asset_edit_request_sha256": preview["request_sha256"],
        })
        marker.write_bytes(marker_raw)
        run = self.root / "failed-run"
        run.mkdir()
        (run / "preview.json").write_bytes(canonical_bytes(preview))
        (run / "graph.json").write_bytes(canonical_bytes(graph))
        (run / "submission-intent.json").write_bytes(canonical_bytes({"preview_sha256": preview_sha}))
        pid = "00000000-0000-4000-8000-000000000002"
        (run / "submission-receipt.json").write_bytes(canonical_bytes({"prompt_id": pid}))
        runner = self.root / "run_flux_board.py"
        runner.write_bytes(b"synthetic source")
        comfy = self.root / "comfy"
        folder = comfy / "output" / preview["output_subfolder"]
        folder.mkdir(parents=True)
        meta = b"prompt\x00" + canonical_bytes(graph)
        chunk = (struct.pack(">I", len(meta)) + b"tEXt" + meta
                 + struct.pack(">I", zlib.crc32(b"tEXt" + meta) & 0xffffffff))
        plain = png(832, 480)
        pixels = plain[:-12] + chunk + plain[-12:]
        (folder / "candidate_00001_.png").write_bytes(pixels)

        @contextmanager
        def fake_handle(path, **_kwargs):
            yield io.BytesIO(gate.read_bytes() if path == gate else b"")

        common = dict(template=self.archive, request=self.request, asset=self.asset,
                      runner=runner, run_dir=run, expected_preview=preview_sha)
        with patch.object(edit, "TEMPLATE_SHA256", template_sha), \
             patch.object(edit.bridge, "RUNNER_SHA256", edit._sha(runner.read_bytes())), \
             patch.object(edit, "runner_installation_paths", return_value=(comfy, runner)), \
             patch.object(edit, "_windows_handle", fake_handle), \
             patch.object(edit, "_require_ports_idle"), \
             patch.object(edit.sys, "platform", "win32"), \
             patch.dict(edit.os.environ, {"LOCALAPPDATA": str(local)}), \
             patch.object(edit.subprocess, "Popen", side_effect=AssertionError("GPU denied")), \
             patch.object(edit, "_api", side_effect=AssertionError("network denied")):
            with self.assertRaisesRegex(ValueError, "RECOVERY_PNG_MISMATCH"):
                edit.recover_existing(**common, expected_png="0" * 64)
            self.assertEqual(marker.read_bytes(), marker_raw)
            self.assertFalse((run / "asset-edit-recovery.json").exists())
            receipt_path = edit.recover_existing(**common, expected_png=edit._sha(pixels))
            receipt = json.loads(receipt_path.read_bytes())
            self.assertFalse(receipt["history_verified"])
            self.assertFalse(receipt["production_authorized"])
            self.assertFalse(receipt["model_bytes_reverified"])
            self.assertEqual(receipt["new_gpu_post"], 0)
            self.assertEqual((run / "recovered-candidate.png").read_bytes(), pixels)
            self.assertEqual((run / "flux-draft-in-progress.archived.json").read_bytes(), marker_raw)
            self.assertFalse(marker.exists())
            self.assertFalse((run / "asset-edit-result.json").exists())

    def test_cpu_preview_is_exact_and_never_launches_gpu(self):
        # 05. Prepare needs no renderer or model installation; output is new.
        with patch.object(edit, "TEMPLATE_SHA256", edit._sha(self.archive.read_bytes())), \
             patch.object(edit.subprocess, "Popen", side_effect=AssertionError("GPU launch denied")):
            out = self.root / "preview"
            digest = edit.prepare(template=self.archive, request=self.request, asset=self.asset, output=out)
            self.assertEqual(digest, edit._sha((out / "preview.json").read_bytes()))
            with self.assertRaisesRegex(ValueError, "FRESH_DIRECTORY_REQUIRED"):
                edit.prepare(template=self.archive, request=self.request, asset=self.asset, output=out)
            with patch.object(edit.sys, "platform", "win32"):
                with self.assertRaisesRegex(ValueError, "PREVIEW_CHANGED"):
                    edit.execute(template=self.archive, request=self.request, asset=self.asset,
                                 runner=self.root / "missing.py", output=self.root / "run",
                                 expected_preview="0" * 64)


if __name__ == "__main__":
    unittest.main()
