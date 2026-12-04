# Execution ledger — keyframe research authorization

Plan: 2026-12-03-keyframe-research-authorization.md
Source base: 4366123076d65acf5a7729e9244b77d62adc0d07.

- Ruling: use the active 2.3 stacked architecture branch, not stale default main
  (2.2). No source from old `gen.keyframe` bridge is silently activated.
- Ruling: native worktree tool did not return/create a checkout; verified absence
  and used isolated Git worktree. No installed checkout was changed.
- Ruling: AGENTS prohibits iterative build/test on daily user machines. All
  development test execution goes to GitHub-hosted CPU-only native CI, never the
  user's Mac/Windows worker or a production/self-hosted GPU runner.
- RED: run 47249850459 asserted missing admission module before implementation.
- First Core GREEN: run 47250456447. Additional API/concurrency negatives later.
- Windows initial RED was a missing test `System.IO` import (compile error), not
  proof that the new gate behavior was tested before implementation; corrected.
  Do not present that infrastructure error as a successful behavior test.
- Native Core and Windows gate GREEN at run 47251402338, before final signer/client
  hardening. Final-head CI must be checked separately.
- One source review found missing paired-client composition, namespace pinning
  race and too-short lease. Fixed using current CoreWorkerChallengeClient,
  reference-check adapter, held-lease submit path, WorkerKeyNamespace native
  ancestor handles, pinned read-only weights and approval-bounded execution time.
- Large-file measurements run before requesting the existing 30-second nonce.
  Namespace/file pins remain caller-owned through claim and submission.
- No live gate reads/writes, approval creation, Worker launch, GPU call, image,
  video, model installation or source build on the daily machine in this change.

Original user experiment and approved content are retained unchanged:
`C8B_STYLE_AB_20261203T202800`, ZIP SHA256
`4e16064f4586387208cf59ca36bab29cf858da5dae369f5a0c3363529c01420e`.
No original image, user file path, model bytes or private receipt is committed.
