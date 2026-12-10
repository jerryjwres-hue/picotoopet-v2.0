# Waiting StoryPack draft scope (candidate, CPU only)

The old C8B research ZIP and legacy FLUX identity/LoRA contract are unchanged.
This initial scope layer is NOT a GPU execution entry or an install recommendation.

POST /api/v1/production/keyframe-research/waiting-draft-preview accepts the exact
Core package ID and ZIP hash, kit digest, Goal, Owner commitment, motion digest,
and all three full Core artifact IDs and SHA256 values. It rechecks managed bytes,
current Owner facts, sealed Bible and deterministic kit. The bowl location comes
from the Bible continuity anchor. Scope is 864x1536, three fixed-camera prompts,
one pending-review candidate per shot. It produces no approvals, tasks or GPU
rights. Full scope digest is deterministic.

Remaining execution work: a separate three-reference graph builder using an
independently validated local model graph; exact graph/model/input hashes and
one-round signed execution approval; shared lock/journal and no automatic retry;
PNG provenance and pending-review candidate manifest. Do not import the preview
into the C8B ZIP executor or use it as a reference/production permit.

## Single-round scope candidate

The separate `waiting-draft-round-preview` returns deterministic seeds, reference-role prompts, exact three image names and hashes. A registered UTF-8 text style lock uses the separate two-image variant described below; it is never silently substituted for an image. The existing research admission service now accepts a B-scoped request only when all three tasks, exact current scope, prompt hashes and ordered assets match Core. It uses one immutable experiment per Creative Package, creates Pending only and rejects renewal/continuation. The Core execution gate deliberately remains locked (`WAITING_DRAFT_EXECUTOR_NOT_ACTIVATED`) until the new Windows three-reference signer/collector is integrated. No production activation or install recommendation.

## Same-EXE operator path candidate

Prepare `waiting-draft.zip` and its adjacent `round-request.json` using the CPU-only builder. In the existing Task Center choose **导入 B 首帧方案（整组/单镜）**, select the request, then approve the exact execution grant once in Approval Center. The B adapter verifies the frozen scope and exact local references, exact FLUX.2 Klein topology (28 nodes for three images, 23 nodes for two images plus a text style lock), model/ZIP bytes, HOLD + armed, no uncertain journal work, and no competing ports/GPU activity. It starts only the existing private local Comfy installation on fixed 8190 with API nodes disabled, makes three sequential signed attempts, collects verified 864x1536 PNGs, and publishes `keyframe-candidates.json` with B-only pending-review schema. No old A runner main, C8B hash, LoRA, video task, retry, HOLD change or automatic approval. A failure stops the round; uncertain or incomplete execution retains the existing marker and must be reconciled, not rerun. This is a source candidate, not live inference certification.

## Registered text style lock (no replacement asset)

For an already frozen `text/plain` style slot, Core re-reads the exact registered UTF-8 bytes (maximum 16 KiB), binds the text and original ID/SHA in the scope, and includes it in each frozen positive prompt. The CPU builder preserves `assets/style.txt` and builds exactly two LoadImage nodes and four ReferenceLatent nodes; image styles retain the original three-image path. Core grants/signs two image witnesses for the text variant, while the scope and task prompt hash retain the style identity. Neither format changes the one-round budget or grants production approval. The existing 8188/8190 idle-port requirement remains; before an authorized round, the operator must normally close an idle ComfyUI Desktop listener rather than bypass the gate. Do not alter a busy external process or generate before explicit Owner approval.

## Explicit single-shot candidate (source candidate, no GPU authorization)

The existing preview request optionally accepts `selection: {"shot_id":"S02","order":2,"candidate_id":"<32 lowercase hex characters>"}`. The example shot ID is illustrative; use the exact sealed Kit shot ID and order. The full verified scope and all registered assets remain unchanged except for the explicit selection. The preview derives exactly one graph task and a new deterministic seed from the scope digest. A different candidate ID produces an independent scope, bundle, output directory and pending execution approval; the same ID and scope remain idempotent. Without selection, the original three-shot contract is unchanged. The existing CPU builder, Task Center import, signer, journal, HOLD, graph verification and PNG collector are reused. No new approval type, automatic continuation, production reference approval, or overwrite of prior outputs is introduced. For a creative edit use the appropriate newly reviewed/frozen package; do not change a sealed prompt in place. A selected output remains a pending-review single-shot candidate, not a complete three-shot set. Native CI and local acceptance are still required.

The optional `authored-v1` motion projection reuses the existing StoryPack state/action/state fields within the two current event policies. The fixed typed event skeleton describes the planned class of motion, not a semantic proof of the authored text; the complete projected shot text must still be reviewed and pass the existing Bible/Kit quality gates. This is not arbitrary new motion-policy support.
