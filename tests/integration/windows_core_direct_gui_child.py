"""Hosted-only direct GUI child; never a user Core launcher."""

from __future__ import annotations

import os
import sys

_stage = "PREPERMIT"


def require(value: bool, reason: str) -> None:
    if not value:
        raise RuntimeError(reason)


def main() -> None:
    global _stage
    # No site, Core, package imports or token before actual parent WAIT/G.
    require(sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode
            and "site" not in sys.modules and "picotoopet_core" not in sys.modules
            and sys.version_info[:3] == (3, 12, 13)
            and os.environ.get("GITHUB_ACTIONS") == "true"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
            and os.environ.get("RUNNER_OS") == "Windows"
            and os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
            and os.environ.get("GITHUB_REF")
            == "refs/heads/validation/windows-core-direct-gui-eval-20261226"
            and len(sys.argv) == 5, "DIRECT_GUI_HOSTED_ONLY")
    sys.stdout.write("WINDOWS_CORE_DIRECT_GUI_WAIT\n")
    sys.stdout.flush()
    require(sys.stdin.buffer.read(1) == b"G", "DIRECT_GUI_PERMIT_ABSENT")
    token = sys.stdin.buffer.read(43).decode("ascii")
    require(len(token) == 43 and all(c.isalnum() or c in "-_" for c in token),
            "DIRECT_GUI_SYNTHETIC_TOKEN_FORMAT")

    _stage = "PATH_BOOTSTRAP"
    import hashlib
    import importlib
    import runpy
    import socket
    import sqlite3
    import threading
    import time
    from pathlib import Path

    slot, root, fixture = (Path(x).resolve() for x in sys.argv[1:4])
    instance = sys.argv[4]
    runner = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    require(slot.is_relative_to(runner) and root.is_relative_to(runner)
            and not root.exists() and not (slot / "pyvenv.cfg").exists()
            and Path(sys.executable).resolve(strict=True) == slot / "pythonw.exe"
            and Path(sys.prefix).resolve(strict=True) == slot
            and len(instance) == 64 and all(c in "0123456789abcdef" for c in instance)
            and all(p and Path(p).is_absolute() and Path(p).resolve().is_relative_to(slot)
                    for p in sys.path), "DIRECT_GUI_STANDALONE_PATH")
    site = slot / "core-site"
    hook = site / "win32/lib/pywin32_bootstrap.py"
    require({p.name for p in site.glob("*.pth")} == {"pywin32.pth"}
            and hashlib.sha256((site / "pywin32.pth").read_bytes()).hexdigest()
            == "e7cd73df98b91c407dfd96d1f4dd18b7f9a60f29902b92cf5ece79b6eb637b81"
            and hashlib.sha256(hook.read_bytes()).hexdigest()
            == "fd31f27bc85a6b9c974670838b6eefafb32991be4a9f840f96a4f5524df3b3c3",
            "DIRECT_GUI_EXACT_ONLY_ADMITTED_HOOK")
    paths = [site, site / "win32", site / "win32/lib", site / "pythonwin"]
    require(all(p.is_dir() for p in paths), "DIRECT_GUI_ADMITTED_PATHS")
    sys.path.extend(str(p) for p in paths)
    # Equivalent only to the exact admitted pywin32.pth path+bootstrap effect,
    # not general site.main/addsitedir, arbitrary executable .pth or user site.
    loaded = importlib.import_module("pywin32_bootstrap")
    require(Path(loaded.__file__).resolve(strict=True) == hook
            and "site" not in sys.modules, "DIRECT_GUI_EXACT_BOOTSTRAP_ORIGIN")
    _stage = "CORE_IMPORTS"
    helpers = runpy.run_path(str(fixture))
    uvicorn = helpers["uvicorn"]
    core = helpers["picotoopet_core"]
    require(core.__version__ == "2.3.27.1"
            and Path(core.__file__).resolve(strict=True).is_relative_to(site)
            and all(p and Path(p).resolve().is_relative_to(slot) for p in sys.path),
            "DIRECT_GUI_INSTALLED_CORE_ORIGIN")
    _stage = "CREATE_APP"
    root.mkdir()
    settings = helpers["AppSettings"](
        paths=helpers["RuntimePaths"].from_root(root),
        api_token=token, api_host="127.0.0.1", api_port=8765,
    )
    require(not settings.owner_review_registry.credentials, "DIRECT_GUI_OWNER_GRANT_PRESENT")
    app = helpers["create_app"](settings)
    _stage = "LISTENER"
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        listener.bind(("127.0.0.1", 8765))
        server = uvicorn.Server(uvicorn.Config(
            app, host="127.0.0.1", port=8765, log_level="error", access_log=False,
        ))
        thread = threading.Thread(target=server.run, kwargs={"sockets": [listener]}, daemon=True)
        thread.start()
        try:
            deadline = time.monotonic() + 20
            while not server.started:
                require(thread.is_alive() and time.monotonic() < deadline,
                        "DIRECT_GUI_CORE_NOT_READY")
                time.sleep(0.025)
            print("WINDOWS_CORE_DIRECT_GUI_READY " + instance, flush=True)
            _stage = "STOP_DB"
            require(sys.stdin.buffer.read(1) == b"S", "DIRECT_GUI_STOP_ABSENT")
        finally:
            server.should_exit = True
            thread.join(timeout=10)
            require(not thread.is_alive(), "DIRECT_GUI_CORE_STOP_FAILED")
    path = settings.paths.database_file
    require(path.is_file() and path.resolve().is_relative_to(root), "DIRECT_GUI_DB_ONLY_TEMP")
    database = sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=5)
    try:
        for table in ("production_jobs", "production_attempts", "production_packages"):
            require(database.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0] == 0,
                    "DIRECT_GUI_UNEXPECTED_PRODUCTION_STATE")
    finally:
        database.close()
    print("WINDOWS_CORE_DIRECT_GUI_CHILD_CLEAN; FULL_CREATE_APP; NO_OWNER_OR_PRODUCTION",
          flush=True)


if __name__ == "__main__":
    try:
        main()
    except BaseException:
        # Fixed diagnostic only, never print an exception, token, body, path
        # or traceback. It is safe to relay this complete bounded line.
        try:
            sys.stderr.write("WINDOWS_CORE_DIRECT_GUI_CHILD_ERROR=" + _stage + chr(10))
            sys.stderr.flush()
        except BaseException:
            pass
        raise SystemExit(1) from None
