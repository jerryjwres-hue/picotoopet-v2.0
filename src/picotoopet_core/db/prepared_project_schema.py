"""Additive prepared-project authority records; no migration grants a capability."""

PREPARED_PROJECT_SCHEMA = r"""
CREATE TABLE IF NOT EXISTS prepared_project_revisions (
    revision_digest TEXT PRIMARY KEY NOT NULL
      CHECK(length(revision_digest)=64 AND revision_digest NOT GLOB '*[^0-9a-f]*'),
    canonical_json TEXT NOT NULL,
    project_key TEXT NOT NULL,
    subject_key TEXT NOT NULL,
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS prepared_project_approvals (
    approval_id TEXT PRIMARY KEY NOT NULL,
    revision_digest TEXT NOT NULL REFERENCES prepared_project_revisions(revision_digest)
      ON DELETE RESTRICT,
    owner_actor_id TEXT NOT NULL,
    owner_credential_id TEXT NOT NULL,
    registry_revision INTEGER NOT NULL CHECK(registry_revision>=1),
    credential_grant_sha256 TEXT NOT NULL CHECK(length(credential_grant_sha256)=64
      AND credential_grant_sha256 NOT GLOB '*[^0-9a-f]*'),
    approved_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    revoked_at TEXT,
    CHECK(expires_at>approved_at)
);

-- One approval per immutable revision. A renewed grant needs a future explicit protocol.
CREATE UNIQUE INDEX IF NOT EXISTS idx_prepared_project_one_approval
    ON prepared_project_approvals(revision_digest);

-- Separate explicitly enrolled profile; a legacy trusted key alone is not a capability.
CREATE TABLE IF NOT EXISTS prepared_director_capabilities (
    capability_id TEXT PRIMARY KEY NOT NULL,
    producer_profile TEXT NOT NULL
      CHECK(producer_profile='production.prepared-director-comfyui.v1'),
    worker_key_id TEXT NOT NULL REFERENCES production_worker_keys(key_id) ON DELETE RESTRICT,
    executor_id TEXT NOT NULL,
    build_sha256 TEXT NOT NULL CHECK(length(build_sha256)=64
      AND build_sha256 NOT GLOB '*[^0-9a-f]*'),
    renderer_contract_sha256 TEXT NOT NULL CHECK(length(renderer_contract_sha256)=64
      AND renderer_contract_sha256 NOT GLOB '*[^0-9a-f]*'),
    runtime_manifest_sha256 TEXT NOT NULL CHECK(length(runtime_manifest_sha256)=64
      AND runtime_manifest_sha256 NOT GLOB '*[^0-9a-f]*'),
    worker_key_snapshot_sha256 TEXT NOT NULL CHECK(length(worker_key_snapshot_sha256)=64
      AND worker_key_snapshot_sha256 NOT GLOB '*[^0-9a-f]*'),
    registered_by TEXT NOT NULL,
    operator_receipt_sha256 TEXT NOT NULL CHECK(length(operator_receipt_sha256)=64
      AND operator_receipt_sha256 NOT GLOB '*[^0-9a-f]*'),
    enrolled_at TEXT NOT NULL,
    post_enabled INTEGER NOT NULL DEFAULT 0 CHECK(post_enabled IN (0,1)),
    revoked_at TEXT,
    revoked_by TEXT,
    CHECK((revoked_at IS NULL)=(revoked_by IS NULL)),
    UNIQUE(producer_profile,worker_key_id,build_sha256,renderer_contract_sha256,
      runtime_manifest_sha256)
);
CREATE UNIQUE INDEX IF NOT EXISTS idx_prepared_director_one_active_capability
    ON prepared_director_capabilities(producer_profile) WHERE revoked_at IS NULL;

-- A distinct non-authorizing challenge. Never refers to legacy production_jobs.
CREATE TABLE IF NOT EXISTS prepared_director_availability_challenges (
    nonce_digest TEXT PRIMARY KEY NOT NULL CHECK(length(nonce_digest)=64),
    revision_digest TEXT NOT NULL REFERENCES prepared_project_revisions(revision_digest),
    approval_id TEXT NOT NULL REFERENCES prepared_project_approvals(approval_id),
    capability_id TEXT NOT NULL REFERENCES prepared_director_capabilities(capability_id),
    worker_key_id TEXT NOT NULL REFERENCES production_worker_keys(key_id),
    executor_id TEXT NOT NULL,
    worker_public_key_hex TEXT NOT NULL CHECK(length(worker_public_key_hex)=64),
    approval_scope_sha256 TEXT NOT NULL CHECK(length(approval_scope_sha256)=64),
    capability_receipt_sha256 TEXT NOT NULL CHECK(length(capability_receipt_sha256)=64),
    expected_payload_sha256 TEXT NOT NULL CHECK(length(expected_payload_sha256)=64),
    issued_at_unix_ms INTEGER NOT NULL,
    expires_unix_ms INTEGER NOT NULL,
    consumed_at_unix_ms INTEGER,
    accepted_witness_sha256 TEXT,
    CHECK(expires_unix_ms > issued_at_unix_ms AND expires_unix_ms-issued_at_unix_ms<=30000),
    CHECK((consumed_at_unix_ms IS NULL)=(accepted_witness_sha256 IS NULL)),
    CHECK(consumed_at_unix_ms IS NULL OR
      (consumed_at_unix_ms>=issued_at_unix_ms AND consumed_at_unix_ms<expires_unix_ms))
);
CREATE INDEX IF NOT EXISTS idx_prepared_director_active_nonce
    ON prepared_director_availability_challenges(capability_id,revision_digest,expires_unix_ms);

-- Submission is bound to the existing Core queue, never a second scheduler.
CREATE TABLE IF NOT EXISTS prepared_director_submissions (
    revision_digest TEXT PRIMARY KEY NOT NULL
      REFERENCES prepared_project_revisions(revision_digest),
    approval_id TEXT NOT NULL REFERENCES prepared_project_approvals(approval_id),
    capability_id TEXT NOT NULL REFERENCES prepared_director_capabilities(capability_id),
    task_id TEXT NOT NULL UNIQUE REFERENCES tasks(task_id) ON DELETE RESTRICT,
    accepted_nonce_digest TEXT NOT NULL UNIQUE
      REFERENCES prepared_director_availability_challenges(nonce_digest),
    accepted_witness_sha256 TEXT NOT NULL UNIQUE CHECK(length(accepted_witness_sha256)=64),
    shot_mapping_sha256 TEXT NOT NULL CHECK(length(shot_mapping_sha256)=64
      AND shot_mapping_sha256 NOT GLOB '*[^0-9a-f]*'),
    accepted_witness_json TEXT NOT NULL,
    submitted_at_unix_ms INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS prepared_director_shots (
    shot_task_id TEXT PRIMARY KEY NOT NULL,
    project_task_id TEXT NOT NULL REFERENCES prepared_director_submissions(task_id)
      ON DELETE RESTRICT,
    shot_id TEXT NOT NULL,
    ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 1 AND 36),
    request_id TEXT NOT NULL UNIQUE,
    recipe_sha256 TEXT NOT NULL UNIQUE CHECK(length(recipe_sha256)=64),
    dispatcher_fingerprint TEXT NOT NULL UNIQUE CHECK(length(dispatcher_fingerprint)=64),
    state TEXT NOT NULL CHECK(state='PENDING'),
    UNIQUE(project_task_id,ordinal),
    UNIQUE(project_task_id,shot_id COLLATE NOCASE)
);
-- Distinct claim nonces; no legacy/availability nonce grants a lease.
CREATE TABLE IF NOT EXISTS prepared_director_claim_challenges (
    nonce_digest TEXT PRIMARY KEY NOT NULL CHECK(length(nonce_digest)=64),
    project_task_id TEXT NOT NULL REFERENCES prepared_director_submissions(task_id),
    revision_digest TEXT NOT NULL REFERENCES prepared_project_revisions(revision_digest),
    approval_id TEXT NOT NULL REFERENCES prepared_project_approvals(approval_id),
    capability_id TEXT NOT NULL REFERENCES prepared_director_capabilities(capability_id),
    worker_key_id TEXT NOT NULL REFERENCES production_worker_keys(key_id),
    executor_id TEXT NOT NULL,
    worker_public_key_hex TEXT NOT NULL CHECK(length(worker_public_key_hex)=64),
    approval_scope_sha256 TEXT NOT NULL CHECK(length(approval_scope_sha256)=64),
    capability_receipt_sha256 TEXT NOT NULL CHECK(length(capability_receipt_sha256)=64),
    accepted_availability_sha256 TEXT NOT NULL CHECK(length(accepted_availability_sha256)=64),
    shot_mapping_sha256 TEXT NOT NULL CHECK(length(shot_mapping_sha256)=64),
    graphs_json TEXT NOT NULL,
    expected_payload_sha256 TEXT NOT NULL CHECK(length(expected_payload_sha256)=64),
    issued_at_unix_ms INTEGER NOT NULL,
    expires_unix_ms INTEGER NOT NULL,
    consumed_at_unix_ms INTEGER,
    accepted_witness_sha256 TEXT,
    CHECK(expires_unix_ms > issued_at_unix_ms AND expires_unix_ms-issued_at_unix_ms<=30000),
    CHECK((consumed_at_unix_ms IS NULL)=(accepted_witness_sha256 IS NULL)),
    CHECK(consumed_at_unix_ms IS NULL OR
      (consumed_at_unix_ms>=issued_at_unix_ms AND consumed_at_unix_ms<expires_unix_ms))
);
CREATE INDEX IF NOT EXISTS idx_prepared_director_active_claim_nonce
    ON prepared_director_claim_challenges(capability_id,project_task_id,expires_unix_ms);

-- One existing Core task lease, not a renderer reservation or actual shot attempt.
CREATE TABLE IF NOT EXISTS prepared_director_project_claims (
    project_task_id TEXT PRIMARY KEY NOT NULL
      REFERENCES prepared_director_submissions(task_id) ON DELETE RESTRICT,
    accepted_nonce_digest TEXT NOT NULL UNIQUE
      REFERENCES prepared_director_claim_challenges(nonce_digest),
    claim_witness_sha256 TEXT NOT NULL UNIQUE CHECK(length(claim_witness_sha256)=64),
    claim_witness_json TEXT NOT NULL,
    lease_id TEXT NOT NULL UNIQUE,
    attempt_id TEXT NOT NULL UNIQUE REFERENCES task_attempts(attempt_id) ON DELETE RESTRICT,
    lease_token_sha256 TEXT NOT NULL UNIQUE CHECK(length(lease_token_sha256)=64),
    lease_receipt_sha256 TEXT NOT NULL UNIQUE CHECK(length(lease_receipt_sha256)=64),
    claimed_at_unix_ms INTEGER NOT NULL,
    lease_expires_unix_ms INTEGER NOT NULL,
    CHECK(lease_expires_unix_ms>claimed_at_unix_ms AND
      lease_expires_unix_ms-claimed_at_unix_ms<=120000)
);
-- Separate one-shot reservation proof; no renderer submission or terminal state.
CREATE TABLE IF NOT EXISTS prepared_director_reservation_challenges (
    nonce_digest TEXT PRIMARY KEY NOT NULL CHECK(length(nonce_digest)=64),
    project_task_id TEXT NOT NULL REFERENCES prepared_director_project_claims(project_task_id),
    shot_task_id TEXT NOT NULL REFERENCES prepared_director_shots(shot_task_id),
    run_id TEXT NOT NULL,
    shot_attempt INTEGER NOT NULL CHECK(shot_attempt IN (1,2)),
    capability_id TEXT NOT NULL REFERENCES prepared_director_capabilities(capability_id),
    claim_witness_sha256 TEXT NOT NULL CHECK(length(claim_witness_sha256)=64),
    lease_receipt_sha256 TEXT NOT NULL CHECK(length(lease_receipt_sha256)=64),
    lease_token_sha256 TEXT NOT NULL CHECK(length(lease_token_sha256)=64),
    approval_scope_sha256 TEXT NOT NULL CHECK(length(approval_scope_sha256)=64),
    worker_public_key_hex TEXT NOT NULL CHECK(length(worker_public_key_hex)=64),
    expected_payload_sha256 TEXT NOT NULL CHECK(length(expected_payload_sha256)=64),
    issued_at_unix_ms INTEGER NOT NULL,
    expires_unix_ms INTEGER NOT NULL,
    consumed_at_unix_ms INTEGER,
    accepted_witness_sha256 TEXT,
    CHECK(expires_unix_ms>issued_at_unix_ms AND expires_unix_ms-issued_at_unix_ms<=30000),
    CHECK((consumed_at_unix_ms IS NULL)=(accepted_witness_sha256 IS NULL)),
    CHECK(consumed_at_unix_ms IS NULL OR
      (consumed_at_unix_ms>=issued_at_unix_ms AND consumed_at_unix_ms<expires_unix_ms))
);
CREATE INDEX IF NOT EXISTS idx_prepared_director_reservation_challenge_project
    ON prepared_director_reservation_challenges(project_task_id,expires_unix_ms);
CREATE INDEX IF NOT EXISTS idx_prepared_director_reservation_challenge_run
    ON prepared_director_reservation_challenges(run_id);

-- Each exact reservation remains unresolved until positively verified terminal evidence.
-- Expiry/revocation never clears the fixed producer's global gate.
CREATE TABLE IF NOT EXISTS prepared_director_shot_reservations (
    reservation_id TEXT PRIMARY KEY NOT NULL,
    project_task_id TEXT NOT NULL REFERENCES prepared_director_project_claims(project_task_id),
    shot_task_id TEXT NOT NULL REFERENCES prepared_director_shots(shot_task_id),
    capability_id TEXT NOT NULL REFERENCES prepared_director_capabilities(capability_id),
    run_id TEXT NOT NULL UNIQUE,
    shot_attempt INTEGER NOT NULL CHECK(shot_attempt IN (1,2)),
    accepted_nonce_digest TEXT NOT NULL UNIQUE
      REFERENCES prepared_director_reservation_challenges(nonce_digest),
    reservation_witness_sha256 TEXT NOT NULL UNIQUE CHECK(length(reservation_witness_sha256)=64),
    reservation_witness_json TEXT NOT NULL,
    reservation_receipt_sha256 TEXT NOT NULL UNIQUE CHECK(length(reservation_receipt_sha256)=64),
    reserved_at_unix_ms INTEGER NOT NULL,
    reservation_expires_unix_ms INTEGER NOT NULL,
    CHECK(reservation_expires_unix_ms>reserved_at_unix_ms),
    UNIQUE(shot_task_id,shot_attempt)
);
CREATE INDEX IF NOT EXISTS idx_prepared_director_reservation_project
    ON prepared_director_shot_reservations(project_task_id);
-- History-only terminal challenges do not renew the original project lease.
CREATE TABLE IF NOT EXISTS prepared_director_terminal_challenges (
    nonce_digest TEXT PRIMARY KEY NOT NULL CHECK(length(nonce_digest)=64),
    project_task_id TEXT NOT NULL REFERENCES prepared_director_project_claims(project_task_id),
    reservation_id TEXT NOT NULL REFERENCES prepared_director_shot_reservations(reservation_id),
    capability_id TEXT NOT NULL REFERENCES prepared_director_capabilities(capability_id),
    reservation_receipt_sha256 TEXT NOT NULL CHECK(length(reservation_receipt_sha256)=64),
    reservation_witness_sha256 TEXT NOT NULL CHECK(length(reservation_witness_sha256)=64),
    approval_scope_sha256 TEXT NOT NULL CHECK(length(approval_scope_sha256)=64),
    worker_public_key_hex TEXT NOT NULL CHECK(length(worker_public_key_hex)=64),
    capability_receipt_sha256 TEXT NOT NULL CHECK(length(capability_receipt_sha256)=64),
    evidence_json TEXT NOT NULL,
    expected_payload_sha256 TEXT NOT NULL CHECK(length(expected_payload_sha256)=64),
    issued_at_unix_ms INTEGER NOT NULL,
    expires_unix_ms INTEGER NOT NULL,
    consumed_at_unix_ms INTEGER,
    accepted_witness_sha256 TEXT,
    CHECK(expires_unix_ms>issued_at_unix_ms AND expires_unix_ms-issued_at_unix_ms<=30000),
    CHECK((consumed_at_unix_ms IS NULL)=(accepted_witness_sha256 IS NULL)),
    CHECK(consumed_at_unix_ms IS NULL OR
      (consumed_at_unix_ms>=issued_at_unix_ms AND consumed_at_unix_ms<expires_unix_ms))
);
CREATE INDEX IF NOT EXISTS idx_prepared_director_terminal_challenge_reservation
    ON prepared_director_terminal_challenges(reservation_id,expires_unix_ms);

-- Positive historical evidence is not continuation/POST permission.
CREATE TABLE IF NOT EXISTS prepared_director_shot_terminals (
    terminal_id TEXT PRIMARY KEY NOT NULL,
    reservation_id TEXT NOT NULL UNIQUE
      REFERENCES prepared_director_shot_reservations(reservation_id) ON DELETE RESTRICT,
    project_task_id TEXT NOT NULL REFERENCES prepared_director_project_claims(project_task_id),
    accepted_nonce_digest TEXT NOT NULL UNIQUE
      REFERENCES prepared_director_terminal_challenges(nonce_digest),
    terminal_witness_sha256 TEXT NOT NULL UNIQUE CHECK(length(terminal_witness_sha256)=64),
    terminal_witness_json TEXT NOT NULL,
    terminal_receipt_sha256 TEXT NOT NULL UNIQUE CHECK(length(terminal_receipt_sha256)=64),
    outcome TEXT NOT NULL CHECK(outcome IN ('succeeded','known_failure')),
    settled_at_unix_ms INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_prepared_director_terminal_project
    ON prepared_director_shot_terminals(project_task_id);
-- Project lease continuation preserves original signed claim and per-shot cutoff.
CREATE TABLE IF NOT EXISTS prepared_director_continuation_challenges (
    nonce_digest TEXT PRIMARY KEY NOT NULL CHECK(length(nonce_digest)=64),
    project_task_id TEXT NOT NULL REFERENCES prepared_director_project_claims(project_task_id),
    mode TEXT NOT NULL CHECK(mode IN ('heartbeat','recover_after_terminal')),
    continuation_index INTEGER NOT NULL CHECK(continuation_index BETWEEN 1 AND 2048),
    prior_effective_lease_receipt_sha256 TEXT NOT NULL
      CHECK(length(prior_effective_lease_receipt_sha256)=64),
    next_lease_id TEXT NOT NULL,
    next_lease_expires_unix_ms INTEGER NOT NULL,
    settled_terminal_receipt_sha256 TEXT,
    approval_scope_sha256 TEXT NOT NULL CHECK(length(approval_scope_sha256)=64),
    worker_public_key_hex TEXT NOT NULL CHECK(length(worker_public_key_hex)=64),
    capability_receipt_sha256 TEXT NOT NULL CHECK(length(capability_receipt_sha256)=64),
    expected_payload_sha256 TEXT NOT NULL CHECK(length(expected_payload_sha256)=64),
    issued_at_unix_ms INTEGER NOT NULL,
    expires_unix_ms INTEGER NOT NULL,
    consumed_at_unix_ms INTEGER,
    accepted_witness_sha256 TEXT,
    CHECK((mode='heartbeat')=(settled_terminal_receipt_sha256 IS NULL)),
    CHECK(expires_unix_ms>issued_at_unix_ms AND expires_unix_ms-issued_at_unix_ms<=30000),
    CHECK((consumed_at_unix_ms IS NULL)=(accepted_witness_sha256 IS NULL)),
    CHECK(consumed_at_unix_ms IS NULL OR
      (consumed_at_unix_ms>=issued_at_unix_ms AND consumed_at_unix_ms<expires_unix_ms))
);
CREATE INDEX IF NOT EXISTS idx_prepared_director_continuation_challenge_project
    ON prepared_director_continuation_challenges(project_task_id,expires_unix_ms);

CREATE TABLE IF NOT EXISTS prepared_director_lease_continuations (
    continuation_id TEXT PRIMARY KEY NOT NULL,
    project_task_id TEXT NOT NULL REFERENCES prepared_director_project_claims(project_task_id),
    continuation_index INTEGER NOT NULL CHECK(continuation_index BETWEEN 1 AND 2048),
    accepted_nonce_digest TEXT NOT NULL UNIQUE
      REFERENCES prepared_director_continuation_challenges(nonce_digest),
    continuation_witness_sha256 TEXT NOT NULL UNIQUE CHECK(length(continuation_witness_sha256)=64),
    continuation_witness_json TEXT NOT NULL,
    accepted_at_unix_ms INTEGER NOT NULL,
    effective_lease_token_sha256 TEXT NOT NULL CHECK(length(effective_lease_token_sha256)=64),
    continuation_receipt_sha256 TEXT NOT NULL UNIQUE CHECK(length(continuation_receipt_sha256)=64),
    UNIQUE(project_task_id,continuation_index)
);
"""
