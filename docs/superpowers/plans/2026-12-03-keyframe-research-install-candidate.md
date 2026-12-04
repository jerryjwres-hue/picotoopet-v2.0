# Keyframe research install candidate

Implement inline with executing-plans from frozen d5cacc906b4dda924a1ea6ba9b99d3b526e83a0e.
The user's seven requirements are the approved spec; the existing authorization design stays fixed.

- [x] Test frozen ZIP import, real Task Center entry, original PNG identity/collection and occupied-renderer denials in native CI first (RED).
- [x] Connect explicit Task Center import/execute/status/revoke to the existing session, Approval Center, protected Worker signer, shared Journal and loopback Comfy client. Preserve the package and its original approval/provenance bytes; import creates only Pending execution approval.
- [x] Run a CPU-only real Python Core/Windows Worker HTTP round trip with synthetic PNGs and a simulated Comfy transport through the same production executor, including approval, signatures, claims, output hashes and isolation. Keep simulation-only code in tests.
- [ ] Build the exact head with existing native Mac Core and full Windows release lifecycle. Report mandatory gate failures honestly; do not weaken gates or call a callback-only smoke a full chain.
- [ ] Verify stacked base, package SHA256s, provenance and actual artifact links; no merge, live installation, GPU request, model download, or HOLD/LTX changes.

Review focus: hostile ZIP paths/relabeling; occupied GPU queues; PNG metadata/task mismatch; restart/reimport budget; production output escape. No second authority or automatic retries.

## Native test ledger (candidate continuation)

- `0d1deb90`: actual entry absence and other Rendering job were observed RED in run 47257144348.
- `648fa114`: build and admission passed; real public-session E2E found missing research snapshot parent (DirectoryNotFoundException). Research-only directory preparation was corrected, preserving legacy video paths.
- `2735dd5e`: real public Session import -> Pending approval -> formal approval endpoint -> Worker DPAPI/Ed25519 -> Core claim -> simulated Comfy -> four original PNG copies/receipts -> four SQLite attempts succeeded in run 47258592153. No real GPU or production asset registration. Queue-regression fixture initially counted an earlier unapproved preflight; that timing was corrected rather than claiming it covered delayed-queue revocation.
- `cc9b16b5`: native WPF action test observed RED: revoke was disabled during an action. The action counter now disables only import/execute; revoke and refresh remain reachable.
- `df28fe48`: positive four-task E2E and WPF test passed, then corrected real HTTP regression observed RED: revocation during the post-reservation queue request still allowed a POST. Queue readiness now runs before each final live Core prepost check; Submit contains no queue request.
- Full Python suite initially failed to start because PEP735 dependency groups are not pip extras. CI now installs pytest/asyncio/cov explicitly; this was infrastructure failure, not a behavioral test result.
- Final-head native evidence and exact downloadable package hashes are recorded in the PR delivery comment, after immutable-source builds finish. Pending final artifact verification must not be inferred from this source ledger.

All builds/tests above are on disposable GitHub-hosted native runners. The daily Windows/Mac environment has not compiled or installed this branch. No live Core, GPU, LTX permit or HOLD was modified.
