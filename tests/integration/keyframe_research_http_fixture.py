"""Ephemeral native-CI fixture: real Core routes/signatures; CPU PNG Comfy simulator.

Never packaged. No production/user DB, model or renderer is opened.
"""
from datetime import UTC, datetime, timedelta
import time
import argparse
import hashlib
import json
import os
from pathlib import Path

from fastapi import FastAPI
from picotoopet_core.api.app import create_app
from picotoopet_core.config.models import AppSettings
from picotoopet_core.config.paths import RuntimePaths
from picotoopet_core.db.database import Database
from picotoopet_core.production import keyframe_research as research_service


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["core", "comfy", "assert", "assert-revoked", "assert-recovery"])
    parser.add_argument("--root", type=Path, required=True)
    args = parser.parse_args()
    root = args.root.resolve()
    if os.environ.get("CI") != "true" or os.environ.get("KEYFRAME_EPHEMERAL_CI") != "1" or "keyframe-ci-" not in root.name:
        raise SystemExit("EPHEMERAL_CI_REQUIRED")
    if args.mode == "comfy":
        import uvicorn
        from PIL import Image
        from PIL.PngImagePlugin import PngInfo
        app = FastAPI()
        completed = {}
        queue_count = 0
        visible_after = {}

        @app.get("/queue")
        def queue():
            nonlocal queue_count
            if (root / "revoke-on-queue.json").exists():
                queue_count += 1
            if queue_count == 2 and (root / "revoke-on-queue.json").exists():
                import urllib.request
                receipt = json.loads((root / "revoke-on-queue.json").read_text(encoding="utf-8"))
                body = json.dumps({"request_digest": receipt["request_digest"], "reason": "CPU regression: revoke during delayed queue"}).encode()
                request = urllib.request.Request("http://127.0.0.1:18771/api/v1/production/keyframe-research/" + receipt["job_id"] + "/revoke",
                    data=body, headers={"Authorization": "Bearer " + os.environ["KEYFRAME_CI_BEARER"], "Content-Type": "application/json"})
                with urllib.request.urlopen(request, timeout=10) as response:
                    assert response.status == 200
                (root / "revocation-triggered.txt").write_text("yes")
            return {"queue_running": [[1, "other-task"]] if (root / "occupied").exists() else [], "queue_pending": []}

        @app.post("/prompt")
        def render(body: dict):
            graph = body["prompt"]
            prompt_id = f"cpu-only-{len(completed) + 1}"
            save_id, save = next((key, value) for key, value in graph.items() if value["class_type"] == "SaveImage")
            prefix = save["inputs"]["filename_prefix"]
            path = root / "comfy" / "output" / (prefix + "_00001_.png")
            path.parent.mkdir(parents=True, exist_ok=True)
            # 03. Simulate Comfy's runtime LoadImage cache annotation using
            #     the actual synthetic input bytes, not the user's real PNG.
            if (root / "runtime-cache-marker").exists():
                graph = json.loads(json.dumps(graph))
                for node in graph.values():
                    if node["class_type"] == "LoadImage":
                        asset = root / "comfy" / "input" / node["inputs"]["image"]
                        node["is_changed"] = [hashlib.sha256(asset.read_bytes()).hexdigest()]
            metadata = PngInfo()
            metadata.add_text("prompt", json.dumps(graph))
            Image.new("RGB", (8, 8), color=(len(completed), 128, 128)).save(path, pnginfo=metadata)
            # Regression: preserve the native Windows separator in Comfy history.
            # The original fixture normalized it and hid a real collection failure.
            completed[prompt_id] = {"status": {"completed": True, "status_str": "success"},
                "prompt": [1, prompt_id, graph, {}, [save_id]],
                "outputs": {save_id: {"images": [{"filename": path.name,
                    "subfolder": str(Path(prefix).parent), "type": "output"}]}}}
            # 01. Hold the first CPU result long enough for the real 15-second
            #     background Worker poll to encounter the research GPU lock.
            visible_after[prompt_id] = time.monotonic() + (
                20 if prompt_id == "cpu-only-1" and (root / "native-worker-active").exists() else 0)
            (root / "simulated-post-count.txt").write_text(str(len(completed)))
            return {"prompt_id": prompt_id}

        @app.get("/history/{prompt}")
        def history(prompt: str):
            return {prompt: completed[prompt]} if (
                prompt in completed and time.monotonic() >= visible_after[prompt]
                and not (prompt == "cpu-only-1" and (root / "forget-first-history").exists())) else {}
        uvicorn.run(app, host="127.0.0.1", port=8188, log_level="error", access_log=False)
        return
    # 02. Run the entire shipping FastAPI app in a disposable Core root.
    #     No user DB, real model server or external provider is reachable.
    paths = RuntimePaths.from_root(root / "core-runtime")
    if args.mode == "core":
        settings = AppSettings(paths=paths, api_token=os.environ["KEYFRAME_CI_BEARER"],
                               api_host="127.0.0.1", api_port=18771,
                               ollama_base_url="http://127.0.0.1:1",
                               local_intelligence_base_url="http://127.0.0.1:1/v1/")
        app = create_app(settings)
        db = app.state.services.database
    else:
        db = Database(paths.database_file)
        db.open()
        db.apply_migrations()
    if args.mode == "assert-revoked":
        assert db.scalar("SELECT COUNT(*) FROM production_jobs WHERE status='Cancelled'") == 1
        assert (root / "revocation-triggered.txt").exists()
        assert not (root / "simulated-post-count.txt").exists()
        print("KEYFRAME_REVOKED_DURING_QUEUE=DENIED;SIMULATED_COMFY_POSTS=0;REAL_GPU_POST=0")
        return
    if args.mode == "assert-recovery":
        # 01. Independently verify Core facts after a lost reply and restart.
        assert db.scalar("SELECT COUNT(*) FROM production_jobs") == 1
        assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_tasks WHERE status='Succeeded' AND attempt_count=1") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_packages") == 0
        assert db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 4
        assert db.scalar("SELECT COUNT(*) FROM approvals WHERE approval_type='production.keyframe_result_recovery.v1'") == 1
        assert db.scalar("SELECT COUNT(*) FROM approvals WHERE approval_type='production.keyframe_research.v1'") == 2
        assert (root / "simulated-post-count.txt").read_text() == "4"
        plan = json.loads(db.fetchone("SELECT plan_json FROM production_jobs")[0])
        legacy = (root / "legacy-fixture").exists()
        assert plan["execution_task_ids"] == ["B_27183", "A_59321", "B_59321"]
        assert len(plan["recovery_receipts"]) == 1
        assert plan["recovery_receipts"][0]["provenance"] == (
            "OWNER_ACCEPTED_LEGACY_EVIDENCE" if legacy else "OWNER_ACCEPTED_COMPLETE_HISTORY")
        assert (root / "completion-response-lost").exists()
        print("KEYFRAME_RECOVERY_RESTART_E2E=PASS;SIMULATED_COMFY_POSTS=4;RECOVERY_POSTS=0;REAL_GPU_POST=0")
        return
    if args.mode == "assert":
        assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_tasks WHERE status='Succeeded' AND attempt_count=1") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_packages") == 0
        assert (root / "simulated-post-count.txt").read_text() == "4"
        # 03. Independent database evidence, not just a successful client receipt.
        assert db.scalar("SELECT COUNT(*) FROM production_jobs") == 1
        assert db.scalar("SELECT COUNT(*) FROM approvals WHERE approval_type='production.keyframe_research.v1'") == 2
        original = json.loads((root / "original-approval.json").read_text(encoding="utf-8"))
        old = db.fetchone("SELECT * FROM approvals WHERE approval_id=?", (original["approval_id"],))
        assert old["status"] == "Approved" and old["expires_at"] == original["approval_expires_at"]
        plan = json.loads(db.fetchone("SELECT plan_json FROM production_jobs")[0])
        assert plan["reauthorization_history"][-1]["approval_id"] == original["approval_id"]
        assert plan["reauthorization_history"][-1]["plan_digest"] == original["plan_digest"]
        assert plan["approval_id"] != original["approval_id"]
        assert (root / "native-worker-verified").exists()
        print("KEYFRAME_REAUTHORIZATION_NATIVE_WORKER_E2E=PASS;SIMULATED_COMFY_POSTS=4;REAL_GPU_POST=0;PRODUCTION_ASSETS=0")
        print("KEYFRAME_REAL_CORE_WORKER_E2E=PASS;SIMULATED_COMFY_POSTS=4;REAL_GPU_POST=0;PRODUCTION_ASSETS=0")
        return
    identity = json.loads((root / "identity-public.json").read_text(encoding="utf-8"))
    db.execute("INSERT INTO production_worker_keys(key_id,executor_id,public_key_hex,key_fingerprint,registered_by,"
               "operator_receipt_sha256,enrolled_at,trust_model) VALUES(?,?,?,?,?,?,?,?)",
               (identity["key_id"], identity["executor_id"], identity["public_key_hex"], identity["fingerprint"],
                "ephemeral-cpu-ci", hashlib.sha256(b"CI-only-policy").hexdigest(), datetime.now(UTC).isoformat(),
                "OPERATOR_TRUSTED_PRIVATE_HOST_V1"))
    # 04. The fixture advances only the research service's clock, without
    #     rewriting any signed/immutable old approval. Never shipped.
    class ResearchFixtureClock(datetime):
        @classmethod
        def now(cls, tz=None):
            current = datetime.now(UTC)
            marker = root / "advance-approval-clock"
            if marker.exists():
                current += timedelta(hours=2)
            return current.astimezone(tz) if tz is not None else current.replace(tzinfo=None)

    research_service.datetime = ResearchFixtureClock

    @app.middleware("http")
    async def count_worker_polls(request, call_next):
        from fastapi.responses import JSONResponse
        path = request.url.path
        # 02. Simulate old #655's missing Core prompt binding in the disposable
        #     legacy case only, preserving the signed admission and journal.
        if request.method == "POST" and path.endswith("/submitted") and (root / "legacy-fixture").exists() and not (root / "initial-finish-blocked").exists():
            body = await request.json()
            return JSONResponse({"job_id": path.split("/")[-2], "task_id": body["task_id"], "prompt_id": body["prompt_id"]})
        if request.method == "POST" and path.endswith("/finish") and (root / "block-first-finish").exists() and not (root / "initial-finish-blocked").exists():
            (root / "initial-finish-blocked").write_text("yes")
            return JSONResponse({"detail": "CPU fixture interrupted collection"}, status_code=503)
        response = await call_next(request)
        # 03. Simulate a lost response AFTER Core commits the existing result.
        if (request.method == "POST" and path.endswith("/recovery-complete")
                and response.status_code == 200 and (root / "block-first-finish").exists()
                and not (root / "completion-response-lost").exists()):
            (root / "completion-response-lost").write_text("yes")
            return JSONResponse({"detail": "CPU fixture lost commit response"}, status_code=503)
        if request.method == "GET" and request.url.path == "/api/v1/production/jobs" and response.status_code == 200:
            # Only the native Worker calls this route in this fixture.
            with (root / "native-worker-polls").open("a", encoding="utf-8") as stream:
                stream.write("poll\n")
        return response
    import uvicorn
    uvicorn.run(app, host="127.0.0.1", port=18771, log_level="error", access_log=False)


if __name__ == "__main__":
    main()
