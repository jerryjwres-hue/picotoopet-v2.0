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
