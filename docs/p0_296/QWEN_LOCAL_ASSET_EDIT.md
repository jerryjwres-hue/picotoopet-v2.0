# Local Qwen asset edit — independent creative draft

## Scope

Reuse the exact frozen C8B four-image research ZIP only as a technical template.
The A_27183 workflow is the single-image FP8/Lightning graph previously used
locally. The 24-step GGUF three-image graph is not needed for this route.
No old Core approval, task ID, lease, or production permission is reused.
The original ZIP, C8B research state, legacy CGI assets and #695 remain unchanged.

The new request accepts one explicit PNG source, a versioned-style namespace,
asset role (character/scene/prop), edit text and a seed. It preserves the proven
graph's topology and installed model selectors, 4 steps, CFG 1, Euler/simple.
It changes only source filename, two prompt texts, seed and output prefix.
This is a bounded reusable editor, not an arbitrary Comfy graph runner.

## First request: soft animated-film Maotai

Save a new UTF-8 JSON file locally:

~~~json
{
  "schema": "picotoo.local-qwen-asset-edit-request.v1",
  "style_profile": "SHORTFORM_SOFT_CGI",
  "asset_role": "character",
  "asset_sha256": "c6d7e556b8047d06d6ba7c408e8fdde26d3d16dd59d3c029e901847beac8f59b",
  "prompt": "Edit the supplied Maotai image, preserving its exact individual identity, pose, framing, silhouette and facial anatomy. Preserve the original two-tone pink and black nose boundary and hue, amber eyes, eyebrow and cheek markings, brown-gray chest and neck fur, white paws, tail markings and green scarf including its small badge. Change only the rendering treatment: softly grouped layered fur, slightly simplified fine strands, gently rounded forms, polished stylized animated-film materials and soft diffuse lighting. Keep natural adult malamute proportions and a relaxed friendly expression. No exaggerated cartoon anatomy, angry expression, entirely pink nose, felt material or altered coat patterns.",
  "seed": 6486021636106108353
}
~~~

Use the previously imported original C8B ZIP (exact SHA256
4e16064f4586387208cf59ca36bab29cf858da5dae369f5a0c3363529c01420e)
and the original C8B MASTER PNG, not a rejected candidate.
The source and ZIP need not be uploaded to GitHub.

CPU-only prepare:
~~~text
python scripts/run_local_qwen_asset_edit.py --template-zip <original ZIP> --request <request.json> --asset <original MASTER.png> --output-dir <fresh preview directory>
~~~
Inspect graph.json and preview.json once. Report the printed exact preview SHA,
one LoadImage, two prompt encoders, original model names, one KSampler and
one SaveImage. CPU preparation does not verify model file bytes or render.

Only after explicit Owner approval of that exact preview:
~~~text
python scripts/run_local_qwen_asset_edit.py --template-zip <original ZIP> --request <request.json> --asset <original MASTER.png> --output-dir <fresh run directory> --runner <original pinned run_flux_board.py> --preview-sha256 <approved preview SHA> --execute
~~~

The same private Comfy installation is derived from the SHA-pinned FLUX runner.
Execution requires the existing GPU lock, HOLD and armed marker, idle submission
journal, no existing uncertain draft marker, idle 8188/8190 ports, and GPU
memory below the historical threshold. Model hashes are streamed and handles
held read-only; no downloads or environment changes. One new prompt is submitted
to 127.0.0.1:8190, with API nodes disabled. The exact history and PNG graph are
checked. Failure leaves the shared durable marker in place; never auto-retry.
Results stay in a fresh run directory, with a research-only receipt.
An output is not an approved character, scene, prop, or production first frame.

## Evidence and current limitations

The frozen source graph must exist locally. If that graph is unavailable or
the exact configured standalone Comfy installation cannot load its verified
models, stop at the concrete blocker; do not substitute the GGUF graph or
download models. Model compatibility and artistic result require real local
verification. The existing CI test is CPU-only with a synthetic template.
No installer, Core/Worker approval schema or existing FLUX behavior is changed.

## Offline recovery of an already generated edit

For the existing successful PNG with a failed collector, do not rerender or
restart Comfy to obtain history. Only after explicit operator reconciliation
consent, confirm the original renderer is stopped and no other GPU work is
running. Use the original template, request and input, exact preview hash,
full original PNG SHA256, pinned runner and EXISTING failed run directory:

~~~text
python scripts/run_local_qwen_asset_edit.py --template-zip <original ZIP> --request <original request> --asset <original source PNG> --output-dir <existing failed run> --runner <pinned run_flux_board.py> --preview-sha256 <original preview SHA> --expected-png-sha256 <original output SHA> --recover-existing
~~~

Recovery acquires GPU and journal locks, checks HOLD/ports, exact marker and
submission receipts, unique expected output PNG and exact embedded graph.
It saves a separate recovery receipt and byte-identical marker archive
before releasing the marker. No GPU POST, no formal approval. If history was
not persisted, the receipt explicitly records history_verified=false; it
does not fabricate a normal execution receipt. Any mismatch leaves the
marker intact. Windows separator normalization fixes the output comparison,
and future execution preserves history before attempting collection.
