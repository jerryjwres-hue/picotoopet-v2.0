# Frozen C8B CRLF compatibility

Continue PR #366 inline from 6af846f0e9bf5c08e472c70811f5c8c292be3f66.
The user's supplied requirements are the approved scope; no authority redesign.

- [ ] Reconfirm original ZIP SHA and exact CRLF-to-LF equality with each frozen workflow prompt and task digest; record both hashes without changing any input.
- [ ] Native CPU RED: synthetic CRLF files versus LF graphs; LF unchanged; whitespace/content/encoding/cache tampering denied; full public Session/Core/Worker/signature/simulated-render path.
- [ ] Share one strict UTF-8, CRLF-to-LF-only research-prompt hashing rule across importer, original-ZIP verifier, pinned-cache measurements and graph bindings. Other bytes remain strictly hashed. Record original and text hashes; pin cache bytes to exact ZIP entries.
- [ ] Native CI GREEN and independent source review; build only a new Windows candidate with existing installer/lifecycle. Preserve Mac Core installation, global product version, original ZIP/source workflow/model/asset/seed/task/content approval and existing HOLD.
- [ ] Normal exit of #641, formal Windows INSTALL/VERIFY, import original ZIP via new Task Center and present Owner execution approval. No GPU submission before approval, no model download or experiment rebuild.

Root cause: original A/B TXT files contain four CRLF pairs; declared prompt hashes and graph strings use LF. #641 used raw TXT hashes in both import and protected signing. Prior synthetic E2E only used single-line prompts.
