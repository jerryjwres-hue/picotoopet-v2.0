# Keyframe research task admission

Status: source development only; no deployment or GPU authorization is performed.
Base: `4366123076d65acf5a7729e9244b77d62adc0d07` (active architecture stack).

## Existing capability audit

The old `gen.keyframe` executor is not equivalent to the current signed production
plane. Current `P0ThreeShotAcceptanceGate` binds video Core Job/Plan identities;
its LTX permit cannot authorize Qwen, and FLUX's draft bridge is renderer-specific.
Do not change either path or the user's currently installed gate.

## Chosen minimal extension

Use the existing SQLite production jobs/tasks/attempts and approval records,
HandoffApprovalService resource requests, paired B-policy Ed25519 keys, bounded
single-use Worker challenges, and Windows ProductionSubmissionJournal GPU lock.
Add a distinct, closed `research.keyframe.v1` profile and plan/witness signature
domain. The production job's source identity is explicitly an external frozen
research experiment, not a fabricated Creative Package or video plan. Its source
digest is the original ZIP SHA256. No production package or asset registration is
created. No second key registry, approval engine, local allow file or scheduler.

Register one immutable scope per original package digest. Bind experiment ID,
ordered 1–4 distinct task IDs, seeds, exact workflow and positive/negative prompt
hashes, model hashes, source asset hashes/lengths, and research-only output names.
The original C8B package and prior content decision are preserved; execution
approval is represented in the existing approval center, never auto-approved by
a submitted boolean. Expiry/revocation apply before every task and pre-POST check.
The Worker also opens the pinned original ZIP without extraction, checks the
existing task manifests, workflow bytes, prompt entries, model identity records
and asset entries against the proposed task. A declared package digest cannot
relabel unrelated external workflows/prompts. Namespace/file handles remain
retained through submission; the actual LoadImage alias is pinned as well.

Each fresh, domain-separated signed claim consumes one task exactly once in the
same IMMEDIATE transaction as its nonce. Exactly one attempt per task; at most
four. Claims are sequential. Expired/uncertain reservations, failure or revocation
stop the rest; an HTTP retry or a second registration never restores the budget.
Recheck current approval, key, lease and immutable scope immediately before POST.
The Windows gate holds the existing cross-process GPU lock and durable Journal
intent through the submission callback. Never mutate the LTX permit or release
global HOLD. A pending submission in any renderer blocks new work.

## Boundaries and acceptance

Existing video endpoints fail closed for the research profile; research endpoints
reject video plans/signature domains. Core records client hash claims as such,
and a paired private-host Worker must measure bytes before signing; this is not
hardware attestation. Only the existing WPF/Worker can compose the shipping path;
no standalone daily CLI or browser UI is introduced. No local deployment, model
loading, GPU calls or production gate writes in this change.

CPU CI must cover valid four-task sequence, digest/asset/prompt/workflow changes,
fifth task, duplicate registration, duplicate/replayed/concurrent claim, missing
approval, expiry/revocation, key revocation/signature/domain mismatch, partial
failure/uncertain lease, research output namespace, shared GPU contention and
unchanged LTX gate bytes. Native Windows/Mac CI is required before installability.
Source-only or missing native checks must never be called a shipping release.
