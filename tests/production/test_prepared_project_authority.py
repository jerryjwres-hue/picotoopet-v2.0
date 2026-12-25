"""Real isolated Core preview and one-owner approval; no registered producer/GPU."""

from __future__ import annotations

from datetime import UTC, datetime, timedelta

import pytest
from fastapi.testclient import TestClient

# Shared invented fixture from Task1; nothing from user projects.
from test_prepared_project_models import raw, revision

from picotoopet_core.api.app import create_app
from picotoopet_core.config.models import AppSettings
from picotoopet_core.config.paths import RuntimePaths
from picotoopet_core.production.prepared_project_models import (
    canonical_project_digest,
    parse_prepared_project_revision,
)
from picotoopet_core.security.owner_principal import (
    OwnerCredentialConfig,
    OwnerReviewRegistry,
    owner_token_fingerprint,
)

DEVICE = "synthetic-device-never-installed-0001"
OWNER = "a" * 64
NARROW_OWNER = "b" * 64
OTHER_OWNER = "c" * 64
EXPIRED_OWNER = "d" * 64
PREFIX = "/api/v1/production/prepared-projects"
PREPARED_PERMISSION = "production.prepared_project"


def headers(token):
    return {"Authorization": f"Bearer {token}", "Content-Type": "application/json"}


def config(tmp_path, *, with_new_permission):
    def grant(name, token, subjects, permissions, expires_at=None):
        return OwnerCredentialConfig(
            credential_id=f"synthetic-{name}",
            actor_id=f"actor-{name}",
            token_sha256=owner_token_fingerprint(token),
            subject_keys=subjects,
            permissions=permissions,
            registry_revision=1,
            enabled=True,
            expires_at=expires_at,
        )

    new = (PREPARED_PERMISSION,) if with_new_permission else ("owner_facts.review",)
    return AppSettings(
        paths=RuntimePaths.from_root(tmp_path / "synthetic-runtime"),
        api_token=DEVICE,
        owner_review_registry=OwnerReviewRegistry(credentials=(
            grant("owner", OWNER, ("pet:synthetic",), new),
            grant("narrow", NARROW_OWNER, ("pet:synthetic",), ("owner_facts.review",)),
            grant("other", OTHER_OWNER, ("pet:other",), new),
            grant("expired", EXPIRED_OWNER, ("pet:synthetic",), new,
                  datetime.now(UTC) - timedelta(seconds=1)),
        )),
    )


@pytest.fixture(autouse=True)
def no_live_registry(monkeypatch):
    monkeypatch.delenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE", raising=False)


def count_execution_facts(app):
    db = app.state.services.database
    return {
        name: db.fetchone(f"SELECT COUNT(*) AS n FROM {name}")["n"]
        for name in ("tasks", "production_jobs", "production_tasks", "production_attempts")
    }


def post_preview(client, value=None):
    return client.post(
        PREFIX + "/preview", content=raw(value if value is not None else revision()),
        headers=headers(DEVICE),
    )


def test_prepared_project_preview_is_real_persistent_core_route(tmp_path):
    # Existing owner permission is intentionally used so RED is the exact route gap.
    settings = config(tmp_path, with_new_permission=False)
    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51150))
    expected = canonical_project_digest(parse_prepared_project_revision(raw(revision())))
    try:
        before = count_execution_facts(app)
        reply = post_preview(client)
        if reply.status_code == 404:
            pytest.fail("PREPARED_PROJECT_AUTHORITY_RED: preview route absent")
        assert reply.status_code == 200, reply.text
        receipt = reply.json()
        assert receipt["revision_digest"] == expected
        assert receipt["shot_count"] == 19
        assert receipt["planned_frames"] == revision()["planned_frames"]
        assert receipt["state"] == "WAITING_FOR_OWNER_REVIEW"
        assert receipt["approval_id"] is None and receipt["task_id"] is None
        assert receipt["producer_registered"] is False and receipt["can_submit"] is False
        assert receipt["can_publish"] is False
        # Content identity, not caller-chosen idempotency. Byte-order/whitespace replay same.
        again = client.post(PREFIX + "/preview", content=raw(revision()) + b"  \n",
                            headers=headers(DEVICE))
        assert again.status_code == 200 and again.json() == receipt
        # The ordinary interop task endpoint cannot create the dedicated execution type.
        forged = client.post(
            "/api/v1/tasks",
            json={"task_type": "production.prepared-director-project.v1",
                  "payload": {"revision_digest": expected, "owner_approved": True}},
            headers=headers(DEVICE),
        )
        assert forged.status_code == 422
        assert forged.json()["error"]["code"] == "RESERVED_TASK_TYPE"
        assert count_execution_facts(app) == before
    finally:
        client.close()
        app.state.services.close()

    # Reopen actual isolated SQLite-backed Core. No pending task creation.
    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51150))
    try:
        recovered = client.get(PREFIX + "/" + expected, headers=headers(DEVICE))
        assert recovered.status_code == 200 and recovered.json() == receipt
        assert count_execution_facts(app) == before
    finally:
        client.close()
        app.state.services.close()


def test_raw_wire_validation_and_changed_revision_do_not_inherit_approval(tmp_path):
    app = create_app(config(tmp_path, with_new_permission=True))
    client = TestClient(app, client=("127.0.0.1", 51151))
    try:
        healthy = raw(revision())
        bad = healthy.replace(b'"fps":24', b'"fps":24,"fps":24', 1)
        assert bad != healthy
        before = count_execution_facts(app)
        duplicate = client.post(PREFIX + "/preview", content=bad, headers=headers(DEVICE))
        assert duplicate.status_code == 422
        expected = canonical_project_digest(parse_prepared_project_revision(healthy))
        assert client.get(PREFIX + "/" + expected, headers=headers(DEVICE)).status_code == 404
        oversize = healthy + b" " * (128 << 10)
        assert client.post(PREFIX + "/preview", content=oversize,
                           headers=headers(DEVICE)).status_code == 413
        injected = revision()
        injected["owner_approved"] = True
        assert post_preview(client, injected).status_code == 422
        valid = post_preview(client)
        assert valid.status_code == 200
        approval = client.post(PREFIX + "/" + expected + "/owner-approve",
                               json={"revision_digest": expected, "expires_in_seconds": 3600},
                               headers=headers(OWNER))
        assert approval.status_code == 200
        changed = revision()
        changed["shots"][0]["recipe"]["seed"] -= 1
        changed_reply = post_preview(client, changed)
        assert changed_reply.status_code == 200
        new_receipt = changed_reply.json()
        assert new_receipt["revision_digest"] != expected
        assert new_receipt["state"] == "WAITING_FOR_OWNER_REVIEW"
        assert new_receipt["approval_id"] is None and new_receipt["can_submit"] is False
        assert count_execution_facts(app) == before
    finally:
        client.close()
        app.state.services.close()


def test_one_precise_owner_approval_still_holds_without_producer(tmp_path):
    settings = config(tmp_path, with_new_permission=True)
    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51152))
    try:
        before = count_execution_facts(app)
        draft = post_preview(client).json()
        digest = draft["revision_digest"]
        endpoint = PREFIX + "/" + digest + "/owner-approve"
        body = {"revision_digest": digest, "expires_in_seconds": 3600}
        # Preserve the existing owner principal contract: disabled/expired is 401.
        for cannot_approve, status in (
            (DEVICE, 403), (NARROW_OWNER, 403), (OTHER_OWNER, 403), (EXPIRED_OWNER, 401),
        ):
            denied = client.post(endpoint, json=body, headers=headers(cannot_approve))
            assert denied.status_code == status
            assert client.get(PREFIX + "/" + digest, headers=headers(DEVICE)).json() == draft
        # Matching body alone is not sufficient; Owner API must be direct loopback.
        denied = client.post(endpoint, json=body,
                             headers={**headers(OWNER), "X-Forwarded-For": "127.0.0.1"})
        assert denied.status_code == 403
        wrong = {**body, "revision_digest": "a" * 64}
        assert client.post(endpoint, json=wrong, headers=headers(OWNER)).status_code == 409
        for invalid_duration in (86401, True, "3600", 3600.0):
            assert client.post(endpoint, json={**body, "expires_in_seconds": invalid_duration},
                               headers=headers(OWNER)).status_code == 422
        duplicate = raw(body).replace(b'"expires_in_seconds":3600',
                                      b'"expires_in_seconds":60,"expires_in_seconds":3600')
        assert duplicate != raw(body)
        assert client.post(endpoint, content=duplicate, headers=headers(OWNER)).status_code == 422
        assert count_execution_facts(app) == before
        approved = client.post(endpoint, json=body, headers=headers(OWNER))
        assert approved.status_code == 200, approved.text
        receipt = approved.json()
        assert receipt["revision_digest"] == digest
        assert receipt["shot_count"] == 19
        assert receipt["state"] == "OWNER_APPROVED_AWAITING_PRODUCER"
        assert receipt["approval_id"] and receipt["approved_expires_at"]
        assert receipt["producer_registered"] is False
        assert receipt["can_submit"] is False and receipt["task_id"] is None
        assert receipt["can_publish"] is False
        replay = client.post(endpoint, json=body, headers=headers(OWNER))
        assert replay.status_code == 200 and replay.json() == receipt
        # Existing device token can request only this exact approved revision; no registered
        # producer means HOLD, not fake job/queue creation.
        submit = client.post(PREFIX + "/" + digest + "/submit",
                             json={"revision_digest": digest,
                                   "approval_id": receipt["approval_id"]},
                             headers=headers(DEVICE))
        assert submit.status_code == 409
        assert submit.json()["error"]["code"] == "PREPARED_PROJECT_PRODUCER_UNAVAILABLE"
        assert count_execution_facts(app) == before
        assert OWNER not in approved.text and DEVICE not in approved.text
    finally:
        client.close()
        app.state.services.close()

    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51152))
    try:
        observed = client.get(PREFIX + "/" + digest, headers=headers(DEVICE))
        assert observed.status_code == 200 and observed.json() == receipt
        revoked = client.post(PREFIX + "/" + digest + "/owner-revoke",
                              json={"revision_digest": digest,
                                   "approval_id": receipt["approval_id"]},
                              headers=headers(OWNER))
        assert revoked.status_code == 200
        assert revoked.json()["state"] == "OWNER_REVOKED"
        assert revoked.json()["can_submit"] is False
        assert count_execution_facts(app) == before
        submit = client.post(PREFIX + "/" + digest + "/submit",
                             json={"revision_digest": digest,
                                   "approval_id": receipt["approval_id"]},
                             headers=headers(DEVICE))
        assert submit.status_code == 409
        assert count_execution_facts(app) == before
    finally:
        client.close()
        app.state.services.close()


def test_current_credential_expiry_and_registry_revocation_limit_approval(tmp_path, monkeypatch):
    settings = config(tmp_path, with_new_permission=True)
    active = settings.owner_review_registry.credentials[0]
    expires = datetime.now(UTC) + timedelta(minutes=10)
    grant = active.model_copy(update={"expires_at": expires})
    registry = OwnerReviewRegistry(
        credentials=(grant, *settings.owner_review_registry.credentials[1:])
    )
    settings = settings.model_copy(update={"owner_review_registry": registry})
    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51153))
    try:
        before = count_execution_facts(app)
        draft = post_preview(client)
        assert draft.status_code == 200
        digest = draft.json()["revision_digest"]
        endpoint = PREFIX + "/" + digest
        approved = client.post(endpoint + "/owner-approve",
                               json={"revision_digest": digest, "expires_in_seconds": 86400},
                               headers=headers(OWNER))
        assert approved.status_code == 200
        receipt = approved.json()
        assert datetime.fromisoformat(receipt["approved_expires_at"]) == expires
        body = {"revision_digest": digest, "approval_id": receipt["approval_id"]}
        # Configured but absent protected registry must disable current authority.
        monkeypatch.setenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE",
                           str(tmp_path / "synthetic-absent-registry.json"))
        held = client.get(endpoint, headers=headers(DEVICE))
        assert held.status_code == 200
        assert held.json()["state"] == "OWNER_SCOPE_UNAVAILABLE"
        assert held.json()["approval_id"] == receipt["approval_id"]
        assert held.json()["can_submit"] is False
        denied = client.post(endpoint + "/submit", json=body, headers=headers(DEVICE))
        assert denied.status_code == 403
        assert denied.json()["error"]["code"] == "PREPARED_PROJECT_OWNER_SCOPE_UNAVAILABLE"
        assert count_execution_facts(app) == before
    finally:
        client.close()
        app.state.services.close()


@pytest.mark.parametrize("inactive", ["revoked", "expired", "token-rotated"])
def test_inactive_exact_project_approval_cannot_be_regranted_by_replay(tmp_path, inactive):
    settings = config(tmp_path, with_new_permission=True)
    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51154))
    db = app.state.services.database
    try:
        before_execution = count_execution_facts(app)
        draft = post_preview(client)
        assert draft.status_code == 200
        digest = draft.json()["revision_digest"]
        endpoint = PREFIX + "/" + digest
        approve_body = {"revision_digest": digest, "expires_in_seconds": 3600}
        initial = client.post(
            endpoint + "/owner-approve", json=approve_body, headers=headers(OWNER),
        )
        assert initial.status_code == 200
        approval_id = initial.json()["approval_id"]
        exact = {"revision_digest": digest, "approval_id": approval_id}
        replay_token = OWNER
        if inactive == "revoked":
            result = client.post(endpoint + "/owner-revoke", json=exact, headers=headers(OWNER))
            assert result.status_code == 200
            state = "OWNER_REVOKED"
        elif inactive == "expired":
            # A disposable persisted historical fixture with valid original duration,
            # not a time override of the live registry.
            now = datetime.now(UTC)
            db.execute(
                "UPDATE prepared_project_approvals SET approved_at=?,expires_at=? "
                "WHERE approval_id=?",
                ((now - timedelta(hours=2)).isoformat(),
                 (now - timedelta(hours=1)).isoformat(), approval_id),
            )
            state = "OWNER_APPROVAL_EXPIRED"
        else:
            # Same actor, ID, subject, permission and registry revision; new credential.
            replay_token = "e" * 64
            grants = settings.owner_review_registry.credentials
            rotated = grants[0].model_copy(
                update={"token_sha256": owner_token_fingerprint(replay_token)}
            )
            app.state.services.settings = settings.model_copy(
                update={"owner_review_registry": OwnerReviewRegistry(
                    credentials=(rotated, *grants[1:])
                )}
            )
            state = "OWNER_SCOPE_UNAVAILABLE"
            previous_token_reply = client.post(
                endpoint + "/owner-approve", json=approve_body, headers=headers(OWNER),
            )
            assert previous_token_reply.status_code == 401
        observed = client.get(endpoint, headers=headers(DEVICE))
        assert observed.status_code == 200
        assert observed.json()["state"] == state
        assert observed.json()["approval_id"] == approval_id
        before = tuple(dict(row) for row in db.fetchall(
            "SELECT * FROM prepared_project_approvals ORDER BY rowid"
        ))
        replay = client.post(
            endpoint + "/owner-approve", json=approve_body, headers=headers(replay_token),
        )
        assert replay.status_code == 409
        assert replay.json()["error"]["code"] == "PREPARED_PROJECT_APPROVAL_INACTIVE"
        blocked = client.post(endpoint + "/submit", json=exact, headers=headers(DEVICE))
        assert blocked.status_code == (403 if inactive == "token-rotated" else 409)
        if inactive == "token-rotated":
            # A rotated principal cannot use the prior grant as its own.
            denied = client.post(
                endpoint + "/owner-revoke", json=exact, headers=headers(replay_token),
            )
            assert denied.status_code == 403
        assert tuple(dict(row) for row in db.fetchall(
            "SELECT * FROM prepared_project_approvals ORDER BY rowid"
        )) == before
        assert count_execution_facts(app) == before_execution
    finally:
        client.close()
        app.state.services.close()


def test_owner_token_rotation_between_authentication_and_write_is_denied(tmp_path, monkeypatch):
    # Auth dependency sees the original actual registry. Simulate an operator registry
    # change before the service's fresh read, without touching a protected registry file.
    from picotoopet_core.api.routes import prepared_projects

    settings = config(tmp_path, with_new_permission=True)
    app = create_app(settings)
    client = TestClient(app, client=("127.0.0.1", 51155))
    try:
        draft = post_preview(client)
        assert draft.status_code == 200
        digest = draft.json()["revision_digest"]
        grants = settings.owner_review_registry.credentials
        new_grant = grants[0].model_copy(
            update={"token_sha256": owner_token_fingerprint("e" * 64)}
        )
        rotated = OwnerReviewRegistry(credentials=(new_grant, *grants[1:]))
        monkeypatch.setattr(prepared_projects, "current_production_registry", lambda _: rotated)
        before = count_execution_facts(app)
        reply = client.post(
            PREFIX + "/" + digest + "/owner-approve",
            json={"revision_digest": digest, "expires_in_seconds": 3600},
            headers=headers(OWNER),
        )
        assert reply.status_code == 403
        assert reply.json()["error"]["code"] == "PREPARED_PROJECT_OWNER_SCOPE_UNAVAILABLE"
        assert app.state.services.database.scalar(
            "SELECT COUNT(*) FROM prepared_project_approvals"
        ) == 0
        assert count_execution_facts(app) == before
    finally:
        client.close()
        app.state.services.close()
