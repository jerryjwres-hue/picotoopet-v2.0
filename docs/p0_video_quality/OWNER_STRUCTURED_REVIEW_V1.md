# Owner Structured Review v1

This Core-only API creates immutable `state_facts.v1` from an authenticated owner's explicit
field decisions. It is disabled unless the separate owner-review registry from PR #234 is locally
provisioned. Current remote/LAN use is forbidden; the dependency accepts direct loopback only.

## Flow

1. `GET /api/v1/owner-structured-reviews/goals/{goal_id}/proposal`
2. `POST /api/v1/owner-structured-reviews/preview`
3. After the user approves the exact preview, `POST /api/v1/owner-structured-reviews/commit`
   with an `Idempotency-Key` header.

Proposal never accepts evidence IDs from the caller and never returns evidence text or media.
Legacy free text remains `UNKNOWN` unless a prior committed structured review contains the exact
field/value binding.

## Explicit static story opt-in (default OFF)

The optional `story_policy_opt_in` field on Preview request is either `null` (default)
or `"static-pet-story-v1.0.0"`. The latter is an **explicit owner choice** to request
source-bound static pet story semantics, NOT authority to start the Creative/Comfy/GPU path.
Having `BLINK_AND_REOPEN` in `allowed_events` alone must NOT auto-select the policy.

Core checks that the confirmed facts allow both blink-and-reopen and subtle breathing and
at least two static camera framings before returning READY with that selected policy.
The choice is included in the Core-calculated review/preview digests, canonical immutable
Commit value and Commit response. Omitted or null retains the old general Story Gate.
A mismatch, changed selection or altered idempotent replay receives a conflict, not silent
upgrade. This is a *selection and audit contract only*; actual Story Gate adaptation and
rendered-video acceptance remain separate and inactive.

## Field decisions

Every owner-facing field is one of:

- `CONFIRM`: reuse the proposal's persisted, approved typed evidence.
- `CORRECT`: make the supplied typed value a new owner-reviewed canonical fact at Commit.
- `UNKNOWN`: keep the review in `NEEDS_HUMAN`; no model call occurs.

Identity corrections are owner attestations. Pose, scene, camera and allowed-event corrections
are creative intent and do not become observed photo facts. `photo_bytes_verified=false` remains
unchanged unless the separate reference approval workflow verifies actual bytes.

Example decision:

```json
{
  "field_path": "subject_lock.species",
  "decision": "CORRECT",
  "corrected_value": "cat"
}
```

Commit repeats the Preview request plus the exact `source_revision_digest`, `review_digest` and
`preview_digest`. Core recomputes all values while holding one SQLite transaction. Exact replay
returns the original commitment; changed content, stale evidence or digest mismatch returns 409.

The complete machine-readable schema and examples are frozen in
`contracts/openapi/mac_core_v1.openapi.json`.


### #369 — pre-execution subject recovery and research guidance (candidate)

- Recover only an unstarted local pet-only v2 Goal through the existing Owner-authenticated
  `POST /api/v1/owner-structured-reviews/goals/{goal_id}/recover-subject` route.
  Submit exact existing Creative Job, source, objective and original constraints digests,
  the selected subject key, and optionally the verified scoped-story request and bounded
  research guidance. Recovery is not Owner commitment, source attestation or GPU authorization.
- The server reuses existing managed-byte and reviewed-packet verification for a dynamic
  supplement. The original Goal objective, source set and Job are immutable; replay uses the
  original creation constraints. Do not edit the live database or synthesize approval.
- `research_guidance` is advisory only, local-only, and its source attribution is UNVERIFIED.
  Individual artifact SHA256 values identify declared research sources, not proven authorship
  or verified bytes. New scoped StoryPack requests may supply the same optional guidance
  contract; recovered requests supply it at the recovery envelope root.
- The proposal returns `research_guidance_digest` when guidance is present. Windows displays
  the rules and requires an explicit opt-in; it passes the exact Core digest as
  `confirmed_guidance_digest` in preview and commit. The returned preview and commitment must
  match. Selection changes invalidate preview and final consent. Actual model stage context
  and package review marker retain the digest; facts, motion and rendering gates are unchanged.
- The old StoryPack Goal creation button requires an explicit subject selection, shared with
  the existing Film Studio subject field. It keeps the original idempotency key and cannot
  silently create a replacement for an existing legacy Goal.
- This section describes a source candidate, not installed software. Real E01 recovery and
  Owner review remain local operator actions; no GPU work is allowed by these interfaces.


### Legacy workflow-local search references (E01 recovery)

Historical ownerless local Goals can contain `search-NN` references from their own
Discovery result, not globally unique canonical evidence IDs. Recovery and Owner
proposal validate the actual prior Discovery and Synthesis workflow task results,
ResultStore bytes, Goal identity, ordered finding projections and frozen source
set digest. Missing or changed results, aliases absent from the original result,
ledger collisions, and foreign pet evidence fail closed. Search aliases remain
unverified research inference: no synthetic ledger inserts, no change to original
source bytes, no Owner facts or authorization from search output. This is a
Core-only additive recovery fix; the Owner API wire shape is unchanged.


### E01 deterministic projection continuation

Owner-reviewed scene text stays capped at 300 characters. The lossless compiled
scene (fixed bowl, floor, location and accessories) now matches the existing
ShotPlan environment bound of 1200 and unchanged total prompt budget. Owner
preview checks the composed-scene bound before commitment. Explicit loopback
Owner-authenticated `POST /api/v1/owner-structured-reviews/goals/{goal_id}/resume-projection`
accepts the original Job, source digest and commitment ID. It admits only the
terminal legacy scene-overflow failure, revalidates source, assets, prior stage
inputs and quality, and preflights Bible, ShotPlan and keyframe prompts without
calling a model. One idempotent child task preserves the original task and
failed-stage snapshot in its payload; three completed stages are reused.
No new facts, Goal, Job, reference approval or render authorization are created.
Both Core and Worker must support this contract.

### Owner-bound output geometry and historical Script continuation

For new Owner-committed dynamic jobs, Core locks the validated brief output profile and
12-second duration to the reviewed StoryPack before quality evaluation. A model cannot
select a different aspect ratio. The existing Owner-authenticated resume-projection route
also admits the exact historical Script wrong-profile failure: prior PASS records remain
unchanged, the failed Script snapshot and corrected brief digest are bound to one child
task, and the entire deterministic Script/Bible/ShotPlan/KeyframeKit chain is preflighted.
No new model call, review, Goal, asset registration, reference approval or GPU permission.
