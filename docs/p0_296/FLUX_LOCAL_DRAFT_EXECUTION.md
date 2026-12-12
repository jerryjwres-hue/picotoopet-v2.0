# P0-6 — Explicit existing FLUX draft execution

This uses the historically verified original run_flux_board.py (source SHA pinned by preparation) rather than a new graph. It is Windows-only, offline, and opt-in. All output remains creative draft; no Owner approval, production authorization or visual PASS is inferred.

## Operator prerequisites

- Existing Windows Core/Worker local state, explicit valid HOLD plus armed marker, no pending production journal.
- Both 8188 and 8190 idle, no other GPU-heavy application. The original runner checks VRAM.
- Exact historical ComfyUI standalone install, actual maotai_lora_v2.safetensors under its models/loras folder, verified original runner and reference bytes. If the real installed model uses a different registered directory, stop and verify it rather than guessing.
- Frozen Creative Package ZIP SHA and reference map as used by prepare_existing_flux_board_shot.py.

## Single command (local only)

```powershell
# 01. Supply the existing exact local paths; select a fresh run directory.
#     Omit --shot for all three shots; use a new variant for an individual reroll.
python scripts/run_existing_flux_board_batch.py `
  --package $PackageZip --package-sha256 $PackageSha `
  --reference-map $ReferenceMap --runner $OriginalRunner `
  --lora $ActiveLoraV2 --run-dir $NewRunDirectory --variant 0 --execute
```

The command prepares the batch, stages the pinned legacy source and exact reference files, acquires the same GPU lock as the existing Worker, runs the original local FLUX component, then verifies all expected PNG embedded graphs. Import the resulting keyframe-candidates.json in the existing Reference Preview using the parent of the run directory as output root. Multiple variant manifests share that root.

The script does not release HOLD. The production Worker also refuses a new GPU acquisition while a durable flux-draft-in-progress.json marker exists. Failure or timeout leaves the marker for explicit local reconciliation; do not delete it until private Comfy process, ports, GPU activity and results have been checked. An interrupted original runner can leave a child process; this is intentionally not treated as successful termination. A successful full collection and idle ports remove the marker. Real device execution is not claimed by synthetic CI.

## Desktop integration

The installed Reference Preview now provides explicit full-batch and per-shot FLUX actions. Configure the trusted local file `%LOCALAPPDATA%/PicotooPetV2/MediaWorker/v1/flux-draft.json` once with exactly `{"runner_path":"<absolute original run_flux_board.py>","reference_map_root":"<absolute local map folder>"}`. Put each package-specific map at `<reference_map_root>/<64-character Creative Package SHA256>.json`. The desktop downloads and hashes the current Creative ZIP itself and runs only its packaged helper scripts with the fixed historical Python executable. All still candidates remain unreviewed. Up to eight recent completed variant manifests are loaded for preview; old variants remain on disk. No arbitrary remote command or automatic model download is added.

## Reusable local binding (pet-only)

A package-specific map remains an explicit override. For repetitive stories using the same subject and set, create `reusable-bindings.json` in the configured reference_map_root. Its schema is `picotoo.flux-reusable-draft-bindings.v1`, with `subject` (exact frozen Video Bible subject object), `character_master` (existing role/relative_path/sha256 triple), and `scenes` (array of objects with `scene` equal to the exact frozen scene object and `references` containing one scene_master triple). The same catalog can resolve subsequent frozen packages without manual per-package maps. Exact subject/scene match only; new set, different light/palette, commercial product, missing subject or prop/layout-specific work still requires a deliberate package map. It is local draft binding only, not Core artifact registration or Owner approval. Actual reference bytes and original runner are verified by existing prepare().

## Native landscape draft profile

Frozen `video.landscape.v1` Creative Packages use the same original runner and LoRA v2 at 832×480. Frozen `video.vertical.v1` packages retain 864×1536. Historical standalone StoryPack handoffs remain portrait drafts; no automatic profile conversion occurs. The existing FLUX batch and per-shot actions use the same explicit local confirmation, GPU lock, durable marker, and HOLD checks. Landscape candidate manifests bind `flux2.still.832x480.v1` to their source profile and exact PNG geometry. Picking landscape candidates never invokes the portrait one-click LTX path: the three distinct images require explicit preview/rights consent, separate reference approval, and the existing landscape production plan and execution gates. CPU tests and synthetic WPF tests do not certify actual rendering or scene identity.


## Explicit draft-only style and fixed bowl clarification

An existing per-package reference map may include an optional `draft_guidance`
object (schema `picotoo.flux-draft-guidance.v1`). No reusable catalog or old map
needs to change. Copy the exact already-selected UTF-8 style text under the
pinned runner directory and rehash it; the local map does not prove Core
approval. The optional bowl clarification is restricted to the exact frozen
Bible's `fixed bowl position:` anchor and dynamic motion digest, with a fixed
frame side consistent with the reviewed camera axis. No free-form prompt
replacement, motion rewrite, source package mutation, or automatic approval.

Example shape (replace all illustrative values with actual verified local data):

```json
{
  "schema": "picotoo.flux-draft-guidance.v1",
  "style": {"relative_path": "refs_real/style.txt", "sha256": "<exact style SHA256>"},
  "bowl_location": {
    "motion_digest": "<frozen motion digest>",
    "source": "<exact fixed bowl position anchor text>",
    "frame_side": "RIGHT"
  }
}
```

CPU preparation and the normal FLUX GUI batch and reroll actions use the same
adapter. The batch manifest retains the original still prompt hash, separate
applied prompt hash and verified style-byte hash. The jobs prompt is checked
against the actual prepared graph before execution. Every output remains an
unapproved draft. This rendering projection does not change the formal video
motion plan; resolve any remaining production-plan ambiguity through its
normal reviewed production boundary before video execution.


## Isolated original short-form style pilot (no installer required)

Use only after preserving the existing E01 output. This is one S01 exploratory
comparison, not a production asset, approved style or general profile editor.
Use the exact frozen E01 package and existing original runner and LoRA bytes.
Copy a private target style reference into a unique ASCII-named file beneath the
runner directory. Derive a style text from actual visual evidence; do not reuse
the old CGI text. Copy the legacy per-package reference map to a **separate**
file; change its schema to `picotoo.flux-style-pilot-reference-map.v1`, retain
only the exact first shot key, append one final reference role
`style_reference` with exact relative path and SHA256, retain the reviewed bowl
clarification, replace only the style text binding, and add a nonempty
`target_reference_source` operator provenance note. The note does not verify
attribution or rights. Never change the old GUI map or installed #695 files.

Run the existing CPU preparation command with additional `--style-pilot`
and the exact first shot ID, reserving variants 9000 (LoRA strength zero) and
9001 (0.35). Both have the same seed and prompt, with the legacy
`mtai_dog` trigger removed from both to isolate the weight comparison. The
ordinary legacy path still requires the trigger. The pinned model remains
present even at zero weight; the actual builder must preserve the specified
strength and exact reference nodes or fail before GPU. Strength 0.35 is an
exploratory choice, not a calibrated optimum. Keep both preview manifests and
SHA256. Inspect actual reference and prompt content before approval.

Only after explicit Owner draft consent, run the existing Windows execution
command with `--style-pilot --pilot-batch-sha256 <exact prepared batch SHA256>`,
`--shot <first shot ID>`, the matching variant, and a fresh run directory
outside the ordinary app-managed FluxDrafts runs tree. Execution rebuilds and
compares the exact preview manifest before the original runner starts. Shared
GPU lock, HOLD, idle journal, port checks and durable marker remain unchanged.
Never execute both concurrently or retry an uncertain submission. Outputs use
`style-pilot-result.json` with a distinct research schema, not the ordinary
E01 approval manifest. No automatic production import or style promotion.
The new source scripts may be used side-by-side with the installed release;
no Windows or Mac update is required for this limited pilot. Real inputs and
actual runner support remain local verification requirements.


## Independent character master candidate

After the real S01 style comparison, do not sweep more LoRA weights. This
bounded route makes one original character design with the same pinned FLUX
runner, C8B identity reference and one existing private style reference.
There is no A1 scene, prop, E01 package, old prompt or production approval.
Weight 0.35 is the identity-preserving starting choice from the real pilot,
not a validated style optimum. Geometry is 832x480 for a full-body view.

Create an independent JSON request:

```json
{
  "schema": "picotoo.flux-character-master-request.v1",
  "references": [
    {"role": "character_master", "relative_path": "<existing MASTER relative path>", "sha256": "<exact MASTER SHA>"},
    {"role": "style_reference", "relative_path": "<existing SFP reference relative path>", "sha256": "<exact reference SHA>"}
  ],
  "target_reference_source": "V03_F01498_body_profile.png, 49.933s, private user-provided research"
}
```

Use the existing exact runner and LoRA paths. Prepare with
`prepare_existing_flux_board_shot.py --character-request <request> --runner <runner> --lora <lora> --output-dir <fresh CPU preview directory>`.
Inspect the exact graph and prompt; record batch_manifest.json SHA256.
Only with explicit Owner consent, execute
`run_existing_flux_board_batch.py --character-request <request> --runner <runner> --lora <lora> --run-dir <fresh run directory> --pilot-batch-sha256 <CPU preview SHA> --execute`.
The existing GPU lock, HOLD, idle Journal, port checks and durable marker
are unchanged. Result schema and filename character-master-result.json
are independent of E01; no automatic import into approval. One image only;
no repeat, scene design, video production, install or model download.


## Style-first character design (after the legacy-conditioned attempts)

Use the same character-only commands with a NEW request schema
`picotoo.flux-style-first-character-request.v1` and exactly ONE reference
of role `style_reference`: the already measured
V03_F01498_body_profile.png (SHA256
`1dc1f01b70fbd7adf6d93f3e3af014b6de80989dd205c460249ba089090d8b56`).
Retain the private source note. The original identity MASTER is not a
reference. The fixed style-first prompt describes original Maotai identity
facts and proportions in text, with a neutral backdrop. No old story.
The existing --lora argument still identifies and verifies the installed
legacy file for compatibility; the new jobs JSON omits the lora field,
and the actual graph must contain no LoRA node and connect CFGGuider
directly to the base UNET. This is not a zero-strength LoRA.
Prepare one candidate, report exact preview hash, obtain Owner consent,
then execute once using the existing gated character-only runner.
Retain all old results unchanged. Do not promote this candidate until
visual style and identity are reviewed; subsequent identity correction
is separate work.
