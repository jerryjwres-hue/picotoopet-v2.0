# Keyframe research authorization implementation plan

> Implement inline using superpowers:executing-plans; one final code review.

**Goal:** bounded, revocable signed admission for frozen image research tasks.
**Architecture:** extend existing production/approval/trust/journal components;
do not replace the live gate or create a parallel authorization store.
**Spec:** ../specs/2026-12-03-keyframe-research-authorization.md
**Tech:** Python/FastAPI/SQLite/Pydantic/Ed25519; existing C# WPF shared Worker.

## Constraints

- Preserve original experiment and its content approval, never commit private assets.
- At most four task claims, one attempt each, no automatic retries or video.
- No live Core/Worker/gate writes and no GPU calls.
- Daily Windows machine does not compile or run iterative development tests;
  use CPU-only native CI. Write tests first and record RED before implementation.

## Tasks

- [x] Add failing Core admission tests and CPU-only native CI; observe RED.
- [x] Implement strict plan, approval request/revocation, signed sequential claim,
  pre-POST recheck and completion in existing production facts; run Core negatives.
- [x] Add existing Windows Journal/GPU gate integration with fake-submit tests;
  verify it never changes LTX permit and fails closed on uncertainty.
- [ ] Add authenticated routes and regression coverage; review once, fix findings,
  and leave a Draft PR with CI evidence, no deployment or install permission.

## Review focus

Cross-domain tokens, stale approvals, mutable rows, transaction races and crash
between reserve/POST/acknowledgement must not regain a task's execution budget.
Research outputs cannot become production assets. Declared hashes are not
Core-measured local bytes. Existing LTX/Wan behavior and gate file must be stable.
