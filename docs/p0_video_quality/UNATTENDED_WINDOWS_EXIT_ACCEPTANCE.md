# Windows maintenance exit: operator and release checks

This is one application lifecycle operation, not access to the Windows desktop or permission to generate a video. Agents running under the configured Windows account/session may request an ordinary PicotooPet exit. It neither stops Windows nor skips the official installer, protected source rights, HOLD or emergency controls.

## First installation and routine use

Older binaries including Windows preview #748/#752 do not have this entry point. **Never run an unknown switch against an old binary**: it can fall through to the ordinary desktop startup. For the first upgrade only, if the older app is running, its existing tray **Exit** is required. Wait for the GUI and old media-worker processes to leave. Do not simulate keys, terminate a process, log off, reboot or grant remote desktop access to get around an old app's missing command. If already closed, no tray action is necessary.

Use a qualifying, native-tested strict Windows UI Preview installer with the ordinary HOLD, rollback and provenance checks. At installation explicitly choose `-ActivationSelfTest -EnableUnattendedMaintenanceExit` once, then start the verified installed app normally. The default is off. The app's separate local policy is not part of the version pointer: an ordinary upgrade or rollback preserves the current choice, including revocation. To revoke during an authorized maintenance installation use `-DisableUnattendedMaintenanceExit`. Don't edit pointers or permissions manually. A remote model needs an already-authorized local execution agent **in that account/session**; there is no network control endpoint.

On a supported installed version, call the *verified current* `Picotoo Pet AI.exe --maintenance-exit` as that local account, with no additional argument. Capture the redirected standard output and process exit code (the binary is a Windows GUI executable). Only the exact `PICOTOOPET_MAINTENANCE_EXIT=ACCEPTED` receipt and code 0 mean the app accepted the request. They **do not** mean that either process is gone, or that it is safe to install, erase a journal, or restart a render.

- `BUSY`: leave drafts, dialogs and jobs intact. Correct the UI condition or wait for ongoing work as appropriate; no force fallback.
- `DISABLED`: an operator has not enabled this app/version to accept unattended exit. Do not auto-enable it.
- `UNAVAILABLE`: cannot confirm a supported live host. Also possible if the app was already closed; inventory the processes independently. Never interpret it as a successful shutdown.
- `INVALID`: remove additional parameters; no arbitrary actions are supported.
- After acceptance, wait a bounded interval for **all** PicotooPet GUI/worker processes to end. If any remain, state is unknown, or a different session is running the app, stop the upgrade and leave the pointers and worker alone. The strict installer rechecks process absence and HOLD itself. Installation and offline verification remain distinct actions.

## Evidence and scope

1. Candidate hosted preview job: `scripts/ci/test_published_maintenance_exit.py` runs only inside the approved pull request on a disposable GitHub-hosted Windows account, without pairing to a real Core. It uses the packaged installer, payload and SHA; not an alternate console host. It checks opt-in default/install/retention/revocation, malformed input, no-host refusal, a real GUI with its own worker, a synthetic unsaved goal refused without losing text, installer refusal with unchanged pointers, exact accepted receipt, process drain, and post-drain offline verification. It never terminates those processes or starts live GPU work.
2. An in-process synthetic application test should also exercise the modal and non-Home branches and the stop-before-new-dispatch boundary. A real idle native fixture is not evidence of a completed in-flight project render or of safety on every editor screen.
3. A separate *on-device* check requires an already-approved prebuilt build on the intended machine, known rollback, no unsaved work, and an idle production system. Record source/build, EXE hash, unchanged HOLD, actual GUI/worker disappearance and official offline verification. Do not start an artificial live job, claim video acceptance, or repeat the cancelled network-performance tests. If these prerequisites are not met, record on-device status as pending.
