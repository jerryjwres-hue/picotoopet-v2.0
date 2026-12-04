# Keyframe research install candidate

Implement inline with executing-plans from frozen d5cacc906b4dda924a1ea6ba9b99d3b526e83a0e.
The user's seven requirements are the approved spec; the existing authorization design stays fixed.

- [ ] Test frozen ZIP import, real Task Center entry, original PNG identity/collection and occupied-renderer denials in native CI first (RED).
- [ ] Connect explicit Task Center import/execute/status/revoke to the existing session, Approval Center, protected Worker signer, shared Journal and loopback Comfy client. Preserve the package and its original approval/provenance bytes; import creates only Pending execution approval.
- [ ] Run a CPU-only real Python Core/Windows Worker HTTP round trip with synthetic PNGs and a simulated Comfy transport through the same production executor, including approval, signatures, claims, output hashes and isolation. Keep simulation-only code in tests.
- [ ] Build the exact head with existing native Mac Core and full Windows release lifecycle. Report mandatory gate failures honestly; do not weaken gates or call a callback-only smoke a full chain.
- [ ] Verify stacked base, package SHA256s, provenance and actual artifact links; no merge, live installation, GPU request, model download, or HOLD/LTX changes.

Review focus: hostile ZIP paths/relabeling; occupied GPU queues; PNG metadata/task mismatch; restart/reimport budget; production output escape. No second authority or automatic retries.
