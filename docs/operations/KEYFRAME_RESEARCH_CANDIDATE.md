# C8B research candidate handoff

Continuation of PR #366 from d5cacc906b4dda924a1ea6ba9b99d3b526e83a0e.
This is the existing WPF Task Center and paired Core/Worker, not a second host.
Installing or using this candidate was not performed on the user's machines.

## Explicit operator entry

1. Install/VERIFY the prebuilt Mac Core and Windows WPF candidates using their
   existing versioned INSTALL/VERIFY/ROLLBACK lifecycle. Preserve the current
   Core database, pairing, protected Worker key, production gate and model files.
2. In Task Center expand **C8B 四图风格研究 · 独立执行授权** and choose
   **导入冻结 C8B ZIP**. Select the original experiment ZIP. The UI supplies
   `4e16064f4586387208cf59ca36bab29cf858da5dae369f5a0c3363529c01420e`;
   a different archive fails before creating an execution approval.
3. Original ZIP bytes, content/provenance/approval documents, four task manifests,
   prompts and workflows are preserved in a research input cache. This does not
   re-request content approval or treat historical execution booleans as a permit.
   Core creates a separate Pending resource execution approval in the **existing
   Approval Center**, binding all hashes and four IDs. No automatic approval.
4. The owner approves that exact execution scope in Approval Center, then returns
   to Task Center, refreshes, and explicitly chooses **执行已授权四项**. The current
   window is one hour from registration; expired/revoked grants fail closed.
   If a grant expires with the entire job unused, refresh the imported scope and
   explicitly choose **申请新的过期授权**. The local shared lock/journal and Core
   independently deny prior attempts, active leases and uncertain admissions.
   The request creates a new Pending grant only, retains the old approval and
   plan binding in lineage, and keeps the same original package, job and tasks.
   Approve the new grant in the existing Approval Center. Ordinary import,
   status reads, restart and replays do not renew grants. Revoked, rejected or
   partially executed jobs are not eligible.
   Existing operator-trusted Worker enrollment and local key binding are required;
   this entry cannot enroll a key or manufacture a grant.
5. Revoke and refresh stay available during execution. Revocation prevents later
   submissions; it does not claim to undo a POST already accepted by ComfyUI.
   Failure, lost response or uncertain collection leaves the shared Journal closed
   to further rendering. Reimport/restart never resets attempts or retries a POST.

## Exact execution and results

- The same protected signer and single-use Core nonce reserve one attempt per
  task. The existing GPU lock spans snapshots, pins, claim, submission and result.
- Other unresolved Journal work, Core in-flight GPU jobs and nonempty Comfy queues
  block research. No LTX permit or HOLD file is read as Qwen authority or changed.
- Existing configured Comfy data root and fixed loopback client are reused.
  Original raw graph, model bytes and LoadImage bytes are pinned; no rewriting of
  seeds, prompts, reference graph or SaveImage prefix, and no model download.
- Original Comfy PNGs remain under the frozen `PicotooPet_Research/...` prefix.
  Verified create-only copies and per-task JSON receipts are saved under
  `%LOCALAPPDATA%/PicotooPetV2/MediaWorker/v1/research/keyframes/<package-sha>/`.
  Each receipt records job/task/prompt identity, package/workflow/PNG hashes,
  dimensions and byte count. Core stores the corresponding claimed PNG hash.
- Collection requires completed history, exact returned graph, exact SaveImage
  node/prefix, one original PNG and matching PNG prompt metadata. Path escapes,
  wrong-task history/metadata and existing output files fail closed.
- Technical workflow/task identity is not a visual judgment of Maotai identity or
  style. All real candidates still require visual review; no production asset or
  ProductionPackage is registered.

## Evidence and delivery scope

The dedicated native CI uses synthetic models and images on disposable runners.
It drives the shipping public Session import/execute entry over HTTP to real Core
routes, ApprovalService/SQLite and DPAPI/Ed25519 Worker code, with a CPU-only Comfy
simulator. Actual WPF controls are instantiated in a native STA test. A simulation
does not certify real Qwen inference, live pairing, hardware execution or final
artistic quality. Real GPU requests in this development task remain zero.

Mac Core uses its existing native arm64 offline delivery. Windows uses its
existing prebuilt WPF candidate installer and complete application payload, with
the original native INSTALL/VERIFY/ROLLBACK/shortcut checks. Its manifest's
`validation_scope` and `full_release` values must be reported as emitted; an
installable candidate is not a whole-product formal-release certification.
Desktop-pet development and acceptance are outside this user's requested scope.
