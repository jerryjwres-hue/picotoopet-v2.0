"""Ephemeral native-CI fixture: real Core routes/signatures; CPU PNG Comfy simulator.

Never packaged. No production/user DB, model or renderer is opened.
"""
from datetime import UTC, datetime
import argparse
import hashlib
import json
import os
from pathlib import Path
from types import SimpleNamespace

from fastapi import FastAPI
from picotoopet_core.api.errors import install_error_handlers
from picotoopet_core.api.routes import approvals, keyframe_research
from picotoopet_core.db.database import Database
from picotoopet_core.handoffs.approvals import HandoffApprovalService
from picotoopet_core.handoffs.service import HandoffService
from picotoopet_core.queue.repository import QueueRepository


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["core", "comfy", "assert", "assert-revoked"])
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
            metadata = PngInfo()
            metadata.add_text("prompt", json.dumps(graph))
            Image.new("RGB", (8, 8), color=(len(completed), 128, 128)).save(path, pnginfo=metadata)
            completed[prompt_id] = {"status": {"completed": True, "status_str": "success"},
                "prompt": [1, prompt_id, graph, {}, [save_id]],
                "outputs": {save_id: {"images": [{"filename": path.name,
                    "subfolder": str(Path(prefix).parent).replace("\\", "/"), "type": "output"}]}}}
            (root / "simulated-post-count.txt").write_text(str(len(completed)))
            return {"prompt_id": prompt_id}

        @app.get("/history/{prompt}")
        def history(prompt: str):
            return {prompt: completed[prompt]} if prompt in completed else {}
        uvicorn.run(app, host="127.0.0.1", port=8188, log_level="error", access_log=False)
        return
    db = Database(root / "core.sqlite3")
    db.open()
    db.apply_migrations()
    if args.mode == "assert-revoked":
        assert db.scalar("SELECT COUNT(*) FROM production_jobs WHERE status='Cancelled'") == 1
        assert (root / "revocation-triggered.txt").exists()
        assert not (root / "simulated-post-count.txt").exists()
        print("KEYFRAME_REVOKED_DURING_QUEUE=DENIED;SIMULATED_COMFY_POSTS=0;REAL_GPU_POST=0")
        return
    if args.mode == "assert":
        assert db.scalar("SELECT COUNT(*) FROM production_attempts") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_tasks WHERE status='Succeeded' AND attempt_count=1") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 4
        assert db.scalar("SELECT COUNT(*) FROM production_packages") == 0
        assert (root / "simulated-post-count.txt").read_text() == "4"
        print("KEYFRAME_REAL_CORE_WORKER_E2E=PASS;SIMULATED_COMFY_POSTS=4;REAL_GPU_POST=0;PRODUCTION_ASSETS=0")
        return
    identity = json.loads((root / "identity-public.json").read_text(encoding="utf-8"))
    db.execute("INSERT INTO production_worker_keys(key_id,executor_id,public_key_hex,key_fingerprint,registered_by,"
               "operator_receipt_sha256,enrolled_at,trust_model) VALUES(?,?,?,?,?,?,?,?)",
               (identity["key_id"], identity["executor_id"], identity["public_key_hex"], identity["fingerprint"],
                "ephemeral-cpu-ci", hashlib.sha256(b"CI-only-policy").hexdigest(), datetime.now(UTC).isoformat(),
                "OPERATOR_TRUSTED_PRIVATE_HOST_V1"))
    approval_service = HandoffApprovalService(db, QueueRepository(db))
    app = FastAPI()
    install_error_handlers(app)
    app.include_router(keyframe_research.router, prefix="/api/v1")
    app.include_router(approvals.router, prefix="/api/v1")
    app.state.services = SimpleNamespace(database=db, approvals=approval_service,
        handoffs=HandoffService(db, approval_service), settings=SimpleNamespace(api_token=os.environ["KEYFRAME_CI_BEARER"]))
    import uvicorn
    uvicorn.run(app, host="127.0.0.1", port=18771, log_level="error", access_log=False)


if __name__ == "__main__":
    main()
