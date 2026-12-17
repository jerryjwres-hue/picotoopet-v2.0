# One-production Windows Wan release

This path is separate from standing delegated Wan. It never broadens a
one-preview attestation into a reusable grant and it never lifts an emergency
or unexplained HOLD. Only an authorized local operator may deliberately release
this exact production after reviewing the Owner's three permitted first-frame
identities and the signed, matching Mac Core approval and frozen plan.

1. Verify both installed native candidates and the approved paired connection.
   Keep the existing Windows policy in valid armed HOLD. Stop for any pending
   journal entry, unknown previous POST, active GPU operation or unexplained
   HOLD. Resolve existing recovery through its own lifecycle, never by editing
   the production policy or journal.
2. Use the same-EXE operator command
   **--p0-enable-scoped-wan PRODUCTION_JOB_ID PLAN_DIGEST**. The exact job and
   digest must come from the already frozen one-production Core plan. The
   command reads Core's dedicated scoped admission, obtains no lease and makes
   no renderer request. It records the Core approval IDs and expiry and
   consumes one durable local arming slot, then enables only that job and plan.
3. The existing paired Worker requires live scoped admission at selection,
   claim and each new POST. Its signed witness distinguishes this from standing
   authority. Other jobs do not become eligible. Completion, expiry, or
   revocation does not grant any other work. Unknown submissions continue to
   reconcile from the existing journal; no second POST is allowed merely
   because the first result is missing.
4. **--p0-disable-scoped-wan PRODUCTION_JOB_ID PLAN_DIGEST** returns the matching
   policy to armed HOLD, preserving the marker and journal. It cannot replace
   a gate handle held by an in-flight claim or POST; after the handle drains,
   retry the stop deliberately. An already sent renderer request is not
   unsent. Independently revoke the Core approval if further admissions must
   stop. Never remove the once-used local activation record to try again.

If the host stopped between recording the arming slot and publishing the
policy, HOLD can remain in place and replay of the same approval is denied.
This is intentional. Retain the evidence; pursue an authorized new decision
only after verifying that no previous POST is uncertain. Native CI with
synthetic requests is not proof that any host has rendered, or that the video
passed human visual review.
