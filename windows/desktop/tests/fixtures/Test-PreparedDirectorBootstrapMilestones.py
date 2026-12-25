"""Hosted synthetic proof of the exact first-party monitor engine, never real runtime."""
import contextlib
import io
import os
from pathlib import Path
import re
import sys
import threading
import time


def require(condition, reason):
    if not condition:
        raise AssertionError(reason)


def rows(stderr):
    lines = stderr.splitlines()
    result = []
    for line in lines:
        matched = re.fullmatch(r"PICOTOOPET_BOOTSTRAP_STAGE_V1 ([0-9]+) ([0-9]+) ([0-9]+)", line)
        require(matched is not None, "unexpected raw monitor output")
        result.append(tuple(map(int, matched.groups())))
    require(len(result) <= 32, "marker cap")
    require(all(a[1] <= b[1] and a[2] <= b[2] for a, b in zip(result, result[1:])), "nonmonotonic counters")
    return result


def tool_clean(*codes):
    monitor = sys.monitoring
    require(monitor.get_tool(3) is None and monitor.get_tool(4) is None, "tool identity not released")
    require(monitor.get_events(3) == 0 and monitor.get_events(4) == 0, "global event not disabled")
    for code in codes:
        require(monitor.get_local_events(3, code) == 0, "local events not disabled")


def capture(engine, body, targets, stop=20, cap=65536, expected_exception=None):
    stderr = io.StringIO()
    stdout = io.StringIO()
    result = None
    actual_error = None
    with contextlib.redirect_stderr(stderr), contextlib.redirect_stdout(stdout):
        try:
            result = engine(body, targets, stop, cap)
        except BaseException as error:
            actual_error = error
    if expected_exception is None:
        require(actual_error is None, "unexpected fixture exception: " + type(actual_error).__name__)
    else:
        require(isinstance(actual_error, expected_exception), "original expected exception not propagated")
    return result, rows(stderr.getvalue()), stdout.getvalue(), actual_error



def phase_gated_runpy_fixture(raw, ns, engine):
    # Exact production invocation/map with harmless line-aligned code objects.
    # A daemon and an ordinary earlier call traverse the SAME nested code that
    # the intended main phases later invoke, not a duplicate function or mock.
    import runpy
    import tempfile
    import types

    match = re.search(r'internal const string InvokeMonitor\s*=\s*"""\r?\n(.*?)\r?\n""";', raw, re.DOTALL)
    require(match is not None, "exact production monitor map absent")
    invoke = compile(match.group(1), "<first-party-bootstrap-invocation>", "exec")

    def aligned(entries):
        return "\n".join(entries.get(n, "") for n in range(1, max(entries)+1)) + "\n"

    with tempfile.TemporaryDirectory(prefix="prepared-phase-fixture-") as temporary:
        root = Path(temporary)
        source = root / "source"
        py = root / "python"
        packages = root / "site-packages"
        source.mkdir()
        main_path = source / "main.py"
        mime_path = str(py / "Lib" / "mimetypes.py")
        utils_path = str(source / "comfy" / "utils.py")
        torch_path = str(packages / "torch" / "__init__.py")

        def case(skip_nested=False, partial_mime=False):
            actions = []
            mime_scope = {"actions": actions}
            # Explicit return leaves the second line unobserved when partial.
            mime_def = compile(aligned({
                387: "def init(partial=False):",
                395: "    actions.append('mime-first')",
                396: "    if partial: return",
                397: "    actions.append('mime-second')",
            }), mime_path, "exec")
            exec(mime_def, mime_scope)
            mime = mime_scope["init"]
            torch_code = compile(aligned({
                161: "def _load_dll_libraries():",
                251: "    actions.append('loader-enter')",
                256: "    actions.append('first-dll')",
                257: "    actions.append('first-return')",
                270: "    actions.append('fallback')",
                271: "    actions.append('fallback-return')",
                278: "    actions.append('loader-return')",
                280: "_load_dll_libraries()",
                281: "actions.append('torch-loader-return')",
                431: "actions.append('c-enter')",
                434: "actions.append('c-return')",
            }), torch_path, "exec")

            def torch():
                exec(torch_code, {"actions": actions})

            utils_code = compile(aligned({
                20: "torch()",
                21: "actions.append('utils-return')",
            }), utils_path, "exec")

            def utils():
                exec(utils_code, {"torch": torch, "actions": actions})

            def early():
                mime()
                utils()

            def daemon():
                thread = threading.Thread(target=early)
                thread.start()
                thread.join()

            state = types.ModuleType("_prepared_phase_fixture_state")
            state.daemon, state.early, state.mime, state.utils = daemon, early, mime, utils
            state.actions = actions
            state.tool_clean = lambda: tool_clean(mime.__code__, utils_code, torch_code)
            state.skip = skip_nested
            state.partial = partial_mime
            main_path.write_text(aligned({
                1: "import _prepared_phase_fixture_state as state",
                2: "state.daemon()",
                3: "state.early()",
                240: "state.actions.append('main1') if state.skip else state.mime(state.partial)",
                242: "state.actions.append('main4')",
                243: "if state.partial: state.mime()",
                254: "state.actions.append('main5')",
                258: "state.actions.append('main6')",
                266: "state.actions.append('main7') if state.skip else state.utils()",
                268: "state.tool_clean()",
                269: "print('PHASE_APP_OUTPUT')",
            }), encoding="utf-8")
            require(state.__name__ not in sys.modules, "synthetic fixture module already occupied")
            old_argv = sys.argv[:]
            stderr, stdout = io.StringIO(), io.StringIO()
            try:
                sys.modules[state.__name__] = state
                sys.argv = [str(main_path)]
                # Invoke the exact production runpy wrapper and exact map.
                with contextlib.redirect_stderr(stderr), contextlib.redirect_stdout(stdout):
                    exec(invoke, {**ns, "runpy": runpy, "source": str(source), "py": str(py),
                                  "packages": str(packages), "_prepared_bootstrap_observe": engine})
            finally:
                sys.argv = old_argv
                del sys.modules[state.__name__]
            tool_clean(mime.__code__, utils_code, torch_code)
            require(stdout.getvalue() == "PHASE_APP_OUTPUT\n", "synthetic application output changed")
            require(actions.count("mime-first") == (2 if skip_nested else 4 if partial_mime else 3),
                    "synthetic MIME application work changed")
            require(actions.count("loader-enter") == (2 if skip_nested else 3), "synthetic torch work changed")
            observed = rows(stderr.getvalue())
            return [item[0] for item in observed], actions

        actual, _ = case()
        # Existing ungated monitor emits nested 2/3 during early() and stops at
        # a contradictory ordering, reproducing the lost main/torch milestones.
        require(actual == list(range(21)) + [90],
                "PREPARED_DIRECTOR_BOOTSTRAP_PHASE_RED: premature nested marker or lost later phase")
        skipped, _ = case(skip_nested=True)
        require(skipped == [0, 1, 4, 5, 6, 7, 20, 90], "already-loaded nested stages must remain absent")
        partial, _ = case(partial_mime=True)
        require(partial == [0, 1, 2, *range(4, 21), 90], "selected line outside closed phase emitted")


def main():
    require(os.environ.get("GITHUB_ACTIONS") == "true" and os.environ.get("RUNNER_OS") == "Windows"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
            and os.environ.get("GITHUB_REPOSITORY") == "jerryjwres-hue/picotoopet-v2.0"
            and os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch", "hosted Windows synthetic only")
    require(sys.version_info[:3] == (3, 13, 12) and time.monotonic_ns() >= 0, "exact pinned Python version")
    root = Path(__file__).resolve().parents[4]
    source = root / "windows/desktop/src/PicotooPet.Desktop/Services/ProductionReference/PreparedDirectorBootstrapMilestones.cs"
    raw = source.read_text(encoding="utf-8") if source.is_file() else ""
    match = re.search(r'internal const string MonitorCode\s*=\s*"""\r?\n(.*?)\r?\n""";', raw, re.DOTALL)
    if not match:
        print("PREPARED_DIRECTOR_BOOTSTRAP_MONITOR_RED: first-party bounded monitor absent")
        return 1
    # Execute only the reviewed first-party helper string with invented code.
    ns = {"sys": sys, "threading": threading, "os": os}
    exec(compile(match.group(1), "<first-party-bootstrap-monitor>", "exec"), ns)
    engine = ns["_prepared_bootstrap_observe"]
    fake_path = "synthetic/private-name-do-not-output/main.py"
    source_code = (
        "def selected():\n"
        "    for num in range(4):\n"
        "        items.append(num)\n"
        "    return 17\n"
        "daemon = threading.Thread(target=selected)\n"
        "daemon.start()\n"
        "daemon.join()\n"
        "answer = selected()\n"
        "items.append(answer)\n"
        "tool_clean(selected.__code__)\n"
        "print('APP_OUTPUT')\n"
    )
    code = compile(source_code, fake_path, "exec")
    target_map = {(fake_path, "selected", 1): {3: 1, 4: 2}, (fake_path, "<module>", 1): {10: 20}}
    # Identical source line with wrong path, wrong code/name and shifted first line
    # cannot create an observed marker. The daemon hits the real code first.
    other_path = compile("def selected():\n    for num in range(1):\n        pass\n    return 8\nselected()\n", "synthetic/wrong.py", "exec")
    other_name = compile("def impostor():\n    for num in range(1):\n        pass\n    return 8\nimpostor()\n", fake_path, "exec")
    other_first = compile("\ndef selected():\n    pass\n    return 8\nselected()\n", fake_path, "exec")
    # The wrong module code sharing the file name does not reach line10.
    items = []
    scope = {"items": items, "threading": threading, "tool_clean": tool_clean}
    def body():
        exec(other_path, {})
        exec(other_name, {})
        exec(other_first, {})
        exec(code, scope)
        return 42
    result, actual, ordinary, _ = capture(engine, body, target_map)
    require(result == 42 and ordinary == "APP_OUTPUT\n", "application output/result changed")
    require(items == [0, 1, 2, 3, 0, 1, 2, 3, 17], "application work changed")
    require([x[0] for x in actual] == [0, 1, 2, 20, 90], "wrong path/name/line, daemon or loop duplicate marker")
    require("private-name-do-not-output" not in str(actual), "raw path emitted")
    tool_clean(code, scope["selected"].__code__)

    # A synthetic blocking call is measured BEFORE executing its line. Throw the
    # original exception after its bounded wait and never issue later milestones.
    blocked_path = "synthetic/blocked.py"
    blocked = compile("gate.wait(0.04)\nraise TimeoutError('synthetic body')\n", blocked_path, "exec")
    target = {(blocked_path, "<module>", 1): {1: 1, 2: 2}}
    _, observed, _, error = capture(engine, lambda: exec(blocked, {"gate": threading.Event()}), target, expected_exception=TimeoutError)
    require(str(error) == "synthetic body", "original app exception unchanged")
    require([x[0] for x in observed] == [0, 1, 2, 93], "blocked fixture/exception terminal")
    require(observed[2][1] - observed[1][1] >= 20, "line marker actually precedes blocking call")
    tool_clean(blocked)

    # Each unrelated dynamic code location consumes callback budget; cap ends all
    # monitor events, while the ordinary harmless application completes unchanged.
    seen = []
    def many():
        for i in range(100):
            exec(compile("n=1", "synthetic/dynamic-"+str(i), "exec"), {})
            seen.append(i)
        return 17
    result, limited, _, _ = capture(engine, many, {}, cap=32)
    require(result == 17 and len(seen) == 100, "cap changed ordinary app")
    require(limited[-1][0] == 91 and limited[-1][2] == 32, "unrelated callback cap not enforced")
    require([x[0] for x in limited] == [0, 91], "cap terminal not unique")
    tool_clean()

    # A diagnostic callback's transient output error must disable its own machinery
    # and not suppress the normal harmless application result/exception semantics.
    class FailOnce(io.StringIO):
        def __init__(self):
            super().__init__()
            self.failed = False
        def write(self, text):
            if text.startswith("PICOTOOPET_BOOTSTRAP_STAGE_V1 1 ") and not self.failed:
                self.failed = True
                raise OSError("synthetic output error")
            return super().write(text)
    flaky = FailOnce()
    callback_code = compile("value=1\nvalue+=1\n", "synthetic/callback-error.py", "exec")
    callback_target = {("synthetic/callback-error.py", "<module>", 1): {1: 1, 2: 2}}
    body_state = {}
    with contextlib.redirect_stderr(flaky):
        engine(lambda: exec(callback_code, body_state), callback_target, 20, 65536)
    require(flaky.failed and body_state["value"] == 2, "mid-run monitor failure altered ordinary harmless app")
    require([x[0] for x in rows(flaky.getvalue())] == [0, 92], "callback failure terminal or later events")
    tool_clean(callback_code)

    # Simulate a cleanup API failure AFTER actually releasing our own tool.
    # Ordinary return must now fail closed, and on exceptional unwind the
    # application's original exception must not be replaced.
    real_monitor = sys.monitoring
    class CleanupFailure:
        def __getattr__(self, name):
            return getattr(real_monitor, name)
        def free_tool_id(self, tool):
            real_monitor.free_tool_id(tool)
            raise RuntimeError("synthetic cleanup failure")
    sys.monitoring = CleanupFailure()
    try:
        done = []
        _, failed_cleanup, _, _ = capture(engine, lambda: done.append(True), {}, expected_exception=SystemExit)
        require(done == [True] and failed_cleanup[-1][0] == 92, "successful app return with unverifiable cleanup did not hold")
        def app_exception():
            raise ValueError("original harmless exception")
        _, failed_exception, _, error = capture(engine, app_exception, {}, expected_exception=ValueError)
        require(str(error) == "original harmless exception" and failed_exception[-1][0] == 92,
                "cleanup failure replaced original application exception")
    finally:
        sys.monitoring = real_monitor
    tool_clean()

    # A foreign monitor is never stolen, disabled, or globally restarted.
    for occupied in (3, 4):
        sys.monitoring.use_tool_id(occupied,"synthetic-existing-owner")
        called = []
        try:
            _, unavailable, _, _ = capture(engine, lambda: called.append(True), {}, expected_exception=SystemExit)
            require(not called and [x[0] for x in unavailable] == [94], "setup unavailable did not hold")
            require(sys.monitoring.get_tool(occupied) == "synthetic-existing-owner"
                    and sys.monitoring.get_tool(7-occupied) is None, "foreign tool modified")
        finally:
            sys.monitoring.free_tool_id(occupied)
        tool_clean()
    phase_gated_runpy_fixture(raw, ns, engine)
    print("PREPARED_DIRECTOR_BOOTSTRAP_MONITOR=PASS; HOSTED_PYTHON_3_13_12; SYNTHETIC_BOUNDED_MONITOR; NO_RENDERER")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
