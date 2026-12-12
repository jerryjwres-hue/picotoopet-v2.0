"""Synthetic CPU-only B draft bundle. Never executes a model or GPU."""
from __future__ import annotations

import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import prepare_waiting_keyframe_round as module

BUILDER = '''
def build(job, seed, names):
    assert "lora" not in job
    graph = {
        "1": {"class_type":"UNETLoader","inputs":{"unet_name":"flux-2-klein-4b-fp8.safetensors"}},
        "2": {"class_type":"CLIPLoader","inputs":{"clip_name":"qwen_3_4b.safetensors"}},
        "3": {"class_type":"VAELoader","inputs":{"vae_name":"flux2-vae.safetensors"}},
        "4": {"class_type":"CLIPTextEncode","inputs":{"text":job["prompt"],"clip":["2",0]}},
        "20":{"class_type":"EmptyFlux2LatentImage","inputs":{"width":job["w"],"height":job["h"]}},
        "21":{"class_type":"Flux2Scheduler","inputs":{"width":job["w"],"height":job["h"],"steps":4}},
        "23":{"class_type":"RandomNoise","inputs":{"noise_seed":seed}},
        "24":{"class_type":"CFGGuider","inputs":{"model":["1",0],"positive":["121",0]}},
        "27":{"class_type":"SaveImage","inputs":{"filename_prefix":"unused","images":["24",0]}},
    }
    # The actual pinned builder has positive AND negative reference chains.
    prior, negative = "4", "5"
    graph["5"] = {"class_type":"ConditioningZeroOut","inputs":{"conditioning":["4",0]}}
    for i,name in enumerate(names):
        image, ref, neg = str(100+10*i), str(101+10*i), str(102+10*i)
        graph[image] = {"class_type":"LoadImage","inputs":{"image":name}}
        graph[ref] = {"class_type":"ReferenceLatent","inputs":{"conditioning":[prior,0],"latent":[image,0]}}
        graph[neg] = {"class_type":"ReferenceLatent","inputs":{"conditioning":[negative,0],"latent":[image,0]}}
        prior, negative = ref, neg
    graph["24"]["inputs"]["positive"] = [prior,0]
    graph["24"]["inputs"]["negative"] = [negative,0]
    return graph
def main():
    raise AssertionError("never run the renderer")
'''


class WaitingRoundTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve()
        self.runner = self.root / "run_flux_board.py"
        self.runner.write_text(BUILDER, encoding="utf-8")
        p = patch.object(module.bridge, "RUNNER_SHA256", module.digest(self.runner.read_bytes()))
        p.start()
        self.addCleanup(p.stop)
        self.files, refs, source_assets, assets = {}, [], {}, []
        for role in module.ROLE_ORDER:
            raw = ("synthetic-" + role).encode()
            path = self.root / (role + ".png")
            path.write_bytes(raw)
            self.files[role] = path
            identity = {"artifact_id": "asset-" + role, "sha256": module.digest(raw)}
            refs.append({"role": role, **identity, "bytes": len(raw), "media_type": "image/png"})
            source_assets[role] = identity
            assets.append({"name": role + ".png", "sha256": identity["sha256"], "bytes": len(raw)})
        scope = {
            "schema_version":"waiting.keyframe.draft.scope.v1",
            "source":{"creative_package_id":"synthetic-package","assets":source_assets},
            "policy":"dynamic-pet-waiting-v1.0.0", "width":864, "height":1536,
            "assets":refs, "bowl_anchor":"fixed bowl position: lower left foreground",
            **{key:False for key in ("auto_retry","execution_authorized","reference_approved",
                                     "render_authorized","gpu_post_authorized")},
            "shots":[{"shot_id":f"S0{i}","order":i,"candidate_count":1,
                      "approval_status":"PENDING_HUMAN_REVIEW","camera_framing":"medium full-body",
                      "still_prompt":f"Opening state {i}",
                      "prompt_sha256":module.digest(f"Opening state {i}".encode())} for i in range(1,4)],
        }
        scope["scope_digest"] = module.digest(module.canonical(scope))
        tasks = []
        for shot in scope["shots"]:
            prompt = ("First reference: exact character identity only. Second reference: "
                      "exact room layout, fixed empty bowl and camera viewpoint only. "
                      "Third reference: visual style only, not its subject or objects. "
                      "One dog, fixed low full-body camera, same scene and lighting. "
                      + scope["bowl_anchor"] + ". " + shot["still_prompt"])
            tasks.append({"task_id":shot["shot_id"],"assets":assets,"positive_prompt":prompt,
                          "positive_prompt_sha256":module.digest(prompt.encode()),
                          "negative_prompt_sha256":module.digest(b""),
                          "seed":int(module.digest(module.canonical({
                              "scope_digest":scope["scope_digest"],"shot_id":shot["shot_id"]}))[:15],16)})
        self.preview = {"scope":scope,"tasks":tasks,"execution_supported":False,"gpu_post_authorized":False}
        self.round = self.root / "round.json"
        for category,name in (("diffusion_models","flux-2-klein-4b-fp8"),("text_encoders","qwen_3_4b"),("vae","flux2-vae")):
            path = self.root / "models" / category / (name+".safetensors")
            path.parent.mkdir(parents=True)
            path.write_bytes(name.encode())

    def prepare(self, name):
        self.round.write_bytes(module.canonical(self.preview))
        return module.prepare(round_file=self.round,runner=self.runner,asset_files=self.files,
                              comfy_root=self.root,output_dir=self.root/name)

    def test_three_independent_graphs_and_stable_zip(self):
        first = self.prepare("one")
        second = self.prepare("two")
        self.assertEqual(first, second)
        self.assertEqual(len(first["tasks"]), 3)
        with zipfile.ZipFile(self.root/"one"/"waiting-draft.zip") as archive:
            for task in first["tasks"]:
                raw = archive.read("workflows/"+task["task_id"]+".json")
                graph = json.loads(raw)
                self.assertEqual(module.digest(raw),task["workflow_sha256"])
                self.assertEqual(sum(n["class_type"]=="LoadImage" for n in graph.values()),3)
                self.assertEqual(sum(n["class_type"]=="ReferenceLatent" for n in graph.values()),6)
                self.assertFalse(any("lora" in n["class_type"].lower() for n in graph.values()))
        receipt=json.loads((self.root/"one"/"preview-receipt.json").read_bytes())
        self.assertEqual(receipt["gpu_post"],0)
        self.assertFalse(receipt["execution_authorized"])

    def test_frozen_text_style_uses_two_images_and_preserves_original_bytes(self):
        raw = "Soft fur and gentle lighting.\r\nPreserve identity.".encode("utf-8")
        self.files["style"].write_bytes(raw)
        scope = self.preview["scope"]
        style = scope["assets"][2]
        style.update(media_type="text/plain", bytes=len(raw), sha256=module.digest(raw))
        scope["source"]["assets"]["style"]["sha256"] = style["sha256"]
        scope["style_lock_text"] = raw.decode("utf-8")
        scope["scope_digest"] = module.digest(module.canonical({
            k: v for k, v in scope.items() if k != "scope_digest"
        }))
        for task in self.preview["tasks"]:
            task["assets"] = task["assets"][:2]
            task["positive_prompt"] = task["positive_prompt"].replace(
                "Third reference: visual style only, not its subject or objects. ",
                "Apply the following frozen visual style lock, not an additional image: "
                + scope["style_lock_text"] + "\n",
            )
            task["positive_prompt_sha256"] = module.digest(task["positive_prompt"].replace("\r\n", "\n").encode())
            task["seed"] = int(module.digest(module.canonical({
                "scope_digest": scope["scope_digest"], "shot_id": task["task_id"],
            }))[:15], 16)
        request = self.prepare("text")
        with zipfile.ZipFile(self.root / "text" / "waiting-draft.zip") as archive:
            self.assertEqual(archive.read("assets/style.txt"), raw)
            self.assertNotIn("assets/style.png", archive.namelist())
            for task in request["tasks"]:
                graph = json.loads(archive.read("workflows/" + task["task_id"] + ".json"))
                self.assertEqual(sum(n["class_type"] == "LoadImage" for n in graph.values()), 2)
                self.assertEqual(sum(n["class_type"] == "ReferenceLatent" for n in graph.values()), 4)
                self.assertIn(scope["style_lock_text"], graph["4"]["inputs"]["text"])
        self.files["style"].write_bytes(b"changed")
        with self.assertRaises(ValueError):
            self.prepare("changed-style")
        self.assertFalse((self.root / "changed-style").exists())

    def test_explicit_single_shot_candidate_is_separate_and_exact(self):
        # 01. Preserve the original three-shot ZIP and freeze a new candidate
        #     scope using the same registered assets and sealed prompts.
        first = self.prepare("original")
        original = (self.root / "original" / "waiting-draft.zip").read_bytes()
        scope = self.preview["scope"]
        scope["source"]["selection"] = {"shot_id": "S02", "order": 2, "candidate_id": "a" * 32}
        scope["scope_digest"] = module.digest(module.canonical({
            k: v for k, v in scope.items() if k != "scope_digest"
        }))
        for task in self.preview["tasks"]:
            task["seed"] = int(module.digest(module.canonical({
                "scope_digest": scope["scope_digest"], "shot_id": task["task_id"],
            }))[:15], 16)
        with self.assertRaises(ValueError):
            self.prepare("wrong-full-round")
        self.preview["tasks"] = [self.preview["tasks"][1]]
        second = self.prepare("selected")
        self.assertEqual(second["experiment_id"], "waiting-candidate-" + scope["scope_digest"])
        self.assertEqual([t["task_id"] for t in second["tasks"]], ["S02"])
        self.assertNotEqual(first["package_sha256"], second["package_sha256"])
        self.assertNotEqual(first["tasks"][1]["seed"], second["tasks"][0]["seed"])
        self.assertEqual((self.root / "original" / "waiting-draft.zip").read_bytes(), original)
        self.assertEqual(second, self.prepare("same-selection"))
        with zipfile.ZipFile(self.root / "selected" / "waiting-draft.zip") as archive:
            self.assertEqual([p for p in archive.namelist() if p.startswith("workflows/")],
                             ["workflows/S02.json"])
        receipt = json.loads((self.root / "selected" / "preview-receipt.json").read_bytes())
        self.assertEqual(receipt["task_count"], 1)
        self.assertFalse(receipt["execution_authorized"])
        scope["source"]["selection"]["order"] = 1
        scope["scope_digest"] = module.digest(module.canonical({
            k: v for k, v in scope.items() if k != "scope_digest"
        }))
        with self.assertRaises(ValueError):
            self.prepare("bad-order")

    def test_changed_asset_or_prompt_is_rejected_before_bundle(self):
        self.preview["tasks"][0]["positive_prompt"] += " unreviewed edit"
        with self.assertRaises(ValueError):
            self.prepare("bad")
        self.assertFalse((self.root/"bad").exists())
        self.preview["tasks"][0]["positive_prompt"] = self.preview["tasks"][0]["positive_prompt"].removesuffix(" unreviewed edit")
        self.files["scene"].write_bytes(b"changed")
        with self.assertRaises(ValueError):
            self.prepare("bad2")
        self.assertFalse((self.root/"bad2").exists())


if __name__ == "__main__":
    unittest.main()
