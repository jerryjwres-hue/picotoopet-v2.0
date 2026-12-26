"""Hosted evaluation fixture: actual installed Core's full create_app, CPU only.

Uses the existing disposable native TCP fixture pattern (pre-bound own loopback
socket, bounded startup and clean shutdown). No user Core, model, GPU, Worker,
owner credential, delegated grant or production task. A generated bearer is
synthetic and never printed. Existing real TCP admission regression runs
separately from the same offline-built wheel in the acceptance venv.
"""
from __future__ import annotations

import argparse
import http.client
import json
import os
import secrets
import socket
import sqlite3
import sys
import threading
import time
from pathlib import Path

import uvicorn

import picotoopet_core
from picotoopet_core.api.app import create_app
from picotoopet_core.config.models import AppSettings
from picotoopet_core.config.paths import RuntimePaths

_EVALUATION_REF = "refs/heads/validation/windows-core-offline-eval-20261226-r2"


def require(condition: bool, message: str) -> None:
    if not condition:
        raise RuntimeError(message)


def get(port: int, path: str, token: str | None = None) -> tuple[int, dict]:
    # Exact numeric endpoint; http.client does not use ambient proxy or redirects.
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        headers = {} if token is None else {"Authorization": f"Bearer {token}"}
        connection.request("GET", path, headers=headers)
        response = connection.getresponse()
        raw = response.read(65537)
        require(len(raw) <= 65536, "CPU_FIXTURE_RESPONSE_LIMIT")
        body = json.loads(raw)
        require(isinstance(body, dict), "CPU_FIXTURE_RESPONSE_SHAPE")
        return response.status, body
    finally:
        connection.close()


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", required=True, type=Path)
    args = parser.parse_args()
    require(
        os.environ.get("GITHUB_ACTIONS") == "true"
        and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
        and os.environ.get("RUNNER_OS") == "Windows"
        and os.environ.get("GITHUB_REF") == _EVALUATION_REF
        and sys.version_info[:3] == (3, 12, 13),
        "HOSTED_CPU_FIXTURE_ONLY",
    )
    root = args.root.resolve()
    runner = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    require(root.is_relative_to(runner) and not root.exists(), "CPU_FIXTURE_ROOT_NOT_FRESH")
    root.mkdir()
    # Absolutely require the installed wheel, not the checkout/source tree.
    installed = Path(picotoopet_core.__file__).resolve(strict=True)
    require(installed.is_relative_to(Path(sys.prefix).resolve(strict=True))
            and picotoopet_core.__version__ == "2.3.27.1", "INSTALLED_CORE_IDENTITY_MISMATCH")
    token = secrets.token_urlsafe(32)
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
        require(port not in (8188, 8190), "CPU_FIXTURE_RESERVED_RENDER_PORT")
        settings = AppSettings(
            paths=RuntimePaths.from_root(root), api_token=token,
            api_host="127.0.0.1", api_port=port,
        )
        require(not settings.owner_review_registry.credentials, "CPU_FIXTURE_OWNER_GRANT_PRESENT")
        app = create_app(settings)
        server = uvicorn.Server(
            uvicorn.Config(app, host="127.0.0.1", port=port, log_level="error", access_log=False),
        )
        thread = threading.Thread(target=server.run, kwargs={"sockets": [listener]}, daemon=True)
        thread.start()
        try:
            deadline = time.monotonic() + 12
            while not server.started:
                require(thread.is_alive() and time.monotonic() < deadline, "CPU_CORE_NOT_READY")
                time.sleep(0.025)
            status, health = get(port, "/api/v1/health")
            require(status == 200 and health.get("status") == "ok"
                    and health.get("database") == "ok"
                    and health.get("version") == "2.3.27.1", "CPU_CORE_HEALTH_FAILED")
            require(get(port, "/api/v1/workers/status")[0] == 401,
                    "CPU_CORE_DEVICE_AUTH_NOT_REQUIRED")
            require(get(port, "/api/v1/workers/status", token)[0] == 200,
                    "CPU_CORE_DEVICE_AUTH_FAILED")
            owner_path = "/api/v1/owner-structured-reviews/goals/disposable/proposal"
            require(get(port, owner_path, token)[0] == 403,
                    "CPU_CORE_DEVICE_TOKEN_OWNER_AUTHORITY")
            require(get(port, owner_path)[0] == 401, "CPU_CORE_UNPROVISIONED_OWNER_NOT_DENIED")
        finally:
            server.should_exit = True
            thread.join(timeout=8)
            require(not thread.is_alive(), "CPU_CORE_SHUTDOWN_FAILED")
    # Only the just-created fixture SQLite, read-only. No Worker, production
    # lease/attempt or model has been requested.
    path = settings.paths.database_file
    require(path.is_file() and path.resolve().is_relative_to(root), "CPU_FIXTURE_DB_MISSING")
    database = sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=5)
    try:
        for table in ("production_jobs", "production_attempts", "production_packages"):
            count = database.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0]
            require(count == 0, "CPU_FIXTURE_UNEXPECTED_PRODUCTION_STATE")
    finally:
        database.close()
    print("WINDOWS_INSTALLED_CORE_CPU_LOOPBACK=PASS; FULL_CREATE_APP; NO_OWNER_GRANT; NO_GPU")


if __name__ == "__main__":
    main()
