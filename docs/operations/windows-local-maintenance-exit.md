# Windows: unattended, cooperative PicotooPet exit

An agent already trusted to execute software as the **same Windows user in the same login session**
can request the installed desktop app to exit without any tray or keyboard interaction. The app
does not accept a hostname, password, process ID, external agent identity, script or arbitrary verb.
There is no network listener, elevation, Windows service or connection to a third-party agent.
Windows user and session access are the boundary; processes under that account are not isolated
from each other. This authorizes **exit only**, never new production work or changes to media HOLD.

* One-time: use the verified strict-preview installer with `-ActivationSelfTest` and
  `-EnableUnattendedMaintenanceExit` as that user. Launch the desktop normally after verification. The default for a new profile is disabled. An ordinary upgrade preserves the policy.
  Use the same self-test install with `-DisableUnattendedMaintenanceExit` to revoke; rolling back versions does not
  restore a revoked policy. A preflight or failed installation cannot opt in.
* Run the supported current installed **Picotoo Pet AI.exe** with exactly `--maintenance-exit`.
  Capture stdout and the process exit code; do not start it with other verbs or guess support on
  older versions. Old builds without the receiver need their ordinary Exit once for migration.
* `PICOTOOPET_MAINTENANCE_EXIT=ACCEPTED` and exit code 0 acknowledge a **request**, not a stopped
  worker, a successful installation, or a media result. The existing background worker cooperates
  at safe job boundaries; it may legitimately outlive the GUI. Let the maintenance CLI terminate,
  then wait a bounded time for both the old desktop and worker to actually exit. Use the current
  official installer's independent active-process guard; never change, bypass or retry through it.
* `BUSY` (2) refuses to discard in-progress work. A pristine Home can be visible or hidden in the
  tray. Typed text, nondefault selections, other pages, native dialogs, child windows and known
  active UI operations are not safe. A legacy advanced command without trackable completion makes
  automatic exit unavailable for that desktop session even after returning Home; use normal Exit
  after saving or finishing that work. Do not use a timer or a forced kill to assume it completed.
* `DISABLED` (3) means no usable local opt-in or the running executable is not the active one.
  `UNAVAILABLE` (4) means no verified receiver/reply; a timeout is not proof the app stopped.
  `INVALID` (5) means incorrect argument form. On failure, preserve the existing app. Never
  terminate a process, fabricate approval, shut down Windows or change network configuration.
