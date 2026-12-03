"""Native Core HTTP/SQLite/Ed25519 LTX first-attempt admission; no GPU."""

from __future__ import annotations

import hashlib
import json
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace
from uuid import uuid4

import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi import FastAPI
from fastapi.testclient import TestClient

from picotoopet_core.api.errors import install_error_handlers
from picotoopet_core.api.routes import production
from picotoopet_core.production.ltx_admission import LtxWorkerWitnessV12, vendor_intent_digest
from picotoopet_core.production.ltx_plan import LTX_SCOPE, LtxPilotFreezeRequestV12, freeze_ltx_pilot_job, load_frozen_ltx_pilot_plan
from picotoopet_core.production.reference_registration import ReferenceBatchRequestV1
from picotoopet_core.security.auth import require_auth
from test_reference_registration_api import PACKAGE, candidate, payload, state, _v11_service


@pytest.fixture()
def pilot(state, request):
    # 01. Use the existing real Core test repository and a synthetic portrait
    #     Creative ZIP. No production source, private media, or key enrollment.
    db, registration, approval, store, _ = state
    row = db.fetchone("SELECT * FROM creative_packages WHERE creative_package_id=?", (PACKAGE,))
    manifest = json.loads(row["manifest_json"])
    store.resolve_managed_relative(row["package_relpath"]).unlink()
    stages = manifest["stage_results"]
    stages["creative_brief.v1"]["output_profile_id"] = "video.vertical.v1"
    stages["script.v1"]["target_duration_seconds"] = 12
    for beat in stages["script.v1"]["beats"]:
        beat["duration_seconds"] = 4
    for shot in stages["shot_plan.v1"]["shots"]:
        shot["duration_seconds"] = 4
        if getattr(request, "param", None) is not None:
            shot["render_intent"] = "IMAGE_TO_VIDEO"
    location, digest = store.write_creative_package(PACKAGE, manifest)
    db.execute(
        "UPDATE creative_packages SET package_digest=?,package_relpath=?,manifest_json=? "
        "WHERE creative_package_id=?", (digest, location, json.dumps(manifest), PACKAGE),
    )
    raw = payload(digest)
    # 01a. Exercise actual full consent, not just the first-shot legacy path.
    selected_shot = getattr(request, "param", None)
    raw["selected_references"] = [dict(candidate("shot-a"), rights_scope=LTX_SCOPE)]
    if selected_shot is not None:
        raw["selected_references"] = [
            dict(candidate(shot), rights_scope=LTX_SCOPE, sha256=char*64,
                 input_relative_path=f"PicotooPet/references/{char*64}/{shot}.png")
            for shot, char in zip(("shot-a", "shot-b", "shot-t"), "abc", strict=True)
        ]
    receipt = registration.register(
        ReferenceBatchRequestV1.model_validate(raw), idempotency_key="ltx-claim-batch",
    )
    approval.decide_for_control_center(
        approval_id=receipt.approval_id, decision="approve",
        request_digest=receipt.approval_request_digest, idempotency_key="ltx-claim-owner",
        resolved_by="synthetic-fixture", reason="fixture only",
    )
    service = _v11_service(state)
    job = freeze_ltx_pilot_job(service, LtxPilotFreezeRequestV12(
        creative_package_id=PACKAGE, approved_reference_id=receipt.approval_id,
        idempotency_key="ltx-claim-job", selected_shot_id=selected_shot,
    ))
    plan = load_frozen_ltx_pilot_plan(service, job.production_job_id)

    # 02. Real Ed25519 fixture key; the actual enrollment mechanism remains
    #     local-console-only. HTTP cannot set or change this trust model.
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes(
        serialization.Encoding.Raw, serialization.PublicFormat.Raw,
    )
    fingerprint = hashlib.sha256(public).hexdigest()
    key_id, executor = "wk-" + fingerprint[:40], "windows-same-exe-worker"
    db.execute(
        "INSERT INTO production_worker_keys(key_id,executor_id,public_key_hex,key_fingerprint,"
        "registered_by,operator_receipt_sha256,enrolled_at,trust_model) VALUES (?,?,?,?,?,?,?,?)",
        (key_id, executor, public.hex(), fingerprint, "TEST_FIXTURE_ONLY", "a"*64,
         datetime.now(UTC).isoformat(), "OPERATOR_TRUSTED_PRIVATE_HOST_V1"),
    )
    app = FastAPI()
    install_error_handlers(app)
    app.include_router(production.router, prefix="/api/v1")
    app.state.services = SimpleNamespace(production=service)
    app.dependency_overrides[require_auth] = lambda: None
    return SimpleNamespace(db=db, service=service, registration=registration, receipt=receipt,
                           job=job, plan=plan, private=private, key=key_id, executor=executor,
                           root=f"/api/v1/production/jobs/{job.production_job_id}", app=app)


def issue(client, p):
    body = {"worker_key_id": p.key, "executor_id": p.executor, "plan_digest": p.plan.digest()}
    # 03. The legacy challenge route must not admit a held LTX plan.
    assert client.post(p.root + "/worker-challenge", json=body).status_code == 409
    response = client.post(p.root + "/ltx-worker-challenge", json=body)
    assert response.status_code == 200, response.text
    assert response.json()["schema_version"] == "production.ltx.worker_challenge.v1"
    return response.json()


def witness(p, challenge, **changes):
    ref = p.plan.reference_asset
    now = datetime.now(UTC)
    draft = LtxWorkerWitnessV12.model_validate({
        "worker_key_id": p.key, "executor_id": p.executor,
        "production_job_id": p.job.production_job_id, "plan_digest": p.plan.digest(),
        "issued_at": now, "expires_at": now + timedelta(seconds=15), "nonce": challenge["nonce"],
        "worker_executable_sha256": "b"*64, "journal_digest": "c"*64,
        "journal_generation": 0, "journal_state": "NO_PRIOR_POST",
        "references": [{
            "production_task_id": p.plan.production_task_id, "shot_id": p.plan.shot_id,
            "asset_id": ref.asset_id, "approval_id": ref.approval_id,
            "approval_request_digest": ref.approval_request_digest,
            "source_sha256": ref.sha256, "source_bytes": ref.bytes,
            "source_relative_path": ref.input_relative_path,
            "snapshot_sha256": ref.sha256, "snapshot_bytes": ref.bytes,
            "snapshot_receipt_sha256": "d"*64, "graph_digest": vendor_intent_digest(p.plan),
            "snapshot_relative_path": "PicotooPet/snapshots/fixture.png",
        }], "signature": "1"*128,
    })
    draft = draft.model_copy(update=changes)
    return draft.model_copy(update={"signature": p.private.sign(draft.signed_payload()).hex()})


def facts(p):
    return [tuple(row) for row in p.db.fetchall("SELECT * FROM production_jobs")], [
        tuple(row) for row in p.db.fetchall("SELECT * FROM production_tasks")], [
        tuple(row) for row in p.db.fetchall("SELECT * FROM production_attempts")]


def test_ltx_signed_claim_reserves_one_attempt_and_no_legacy_lease(pilot):
    p = pilot
    with TestClient(p.app) as client:
        challenge = issue(client, p)
        proof = witness(p, challenge)
        # 04. Ordinary Bearer cannot allocate the renderer-specific attempt.
        assert client.post(p.root + "/claim", json={"executor_id": p.executor}).status_code == 409
        assert client.post(p.root + "/ltx-claim", json={"executor_id": p.executor}).status_code == 422
        assert not p.db.fetchall("SELECT * FROM production_attempts")
        # The same valid signed request racing in four threads consumes once.
        with ThreadPoolExecutor(max_workers=4) as pool:
            responses = list(pool.map(lambda _: client.post(
                p.root + "/ltx-claim", json=proof.model_dump(mode="json")), range(4)))
        assert sorted(r.status_code for r in responses) == [200, 409, 409, 409]
        body = next(r.json() for r in responses if r.status_code == 200)
        assert body["plan"] == p.plan.model_dump(mode="json")
        assert body["vendor_intent_digest"] == vendor_intent_digest(p.plan)
        assert body["production_task_id"] == p.plan.production_task_id
        row = p.db.fetchone("SELECT * FROM production_jobs")
        assert row["lease_token_digest"] == hashlib.sha256(body["lease_token"].encode()).hexdigest()
        assert row["production_profile"] == "production.ltx.desktop.local.v1"
        assert row["status"] == "Rendering"
        task = p.db.fetchone("SELECT * FROM production_tasks")
        attempt = p.db.fetchone("SELECT * FROM production_attempts")
        assert task["workflow_id"] == p.plan.workflow_id and task["attempt_count"] == 1
        assert attempt["production_attempt_id"] == body["production_attempt_id"]
        assert task["comfy_prompt_id"] is None and attempt["comfy_prompt_id"] is None
        assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 1
        old = facts(p)
        assert client.post(p.root + "/claim", json={"executor_id": p.executor}).status_code == 409
        assert facts(p) == old
        # Expired reservation is not permission for another attempt.
        p.db.execute("UPDATE production_jobs SET lease_expires_at=?",
                     ((datetime.now(UTC) - timedelta(seconds=1)).isoformat(),))
        assert client.post(p.root + "/ltx-claim", json=proof.model_dump(mode="json")).status_code == 409
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1


@pytest.mark.parametrize("case", ["signature", "graph", "journal", "key", "approval", "expired"])
def test_bad_or_revoked_witness_cannot_consume_nonce_or_reserve(pilot, case):
    p = pilot
    with TestClient(p.app) as client:
        challenge = issue(client, p)
        proof = witness(p, challenge)
        if case == "signature":
            proof = proof.model_copy(update={"signature": "2"*128})
        elif case == "graph":
            ref = proof.references[0].model_copy(update={"graph_digest": "f"*64})
            proof = witness(p, challenge, references=(ref,))
        elif case == "journal":
            proof = witness(p, challenge, journal_state="UNCERTAIN")
        elif case == "key":
            p.db.execute("UPDATE production_worker_keys SET revoked_at=?",
                         (datetime.now(UTC).isoformat(),))
        elif case == "approval":
            p.registration.revoke(
                p.receipt.approval_id, request_digest=p.receipt.approval_request_digest,
                reason="fixture revoke",
            )
        else:
            now = datetime.now(UTC)
            proof = witness(p, challenge, issued_at=now-timedelta(seconds=20),
                            expires_at=now-timedelta(seconds=5))
        before = facts(p)
        response = client.post(p.root + "/ltx-claim", json=proof.model_dump(mode="json"))
        assert response.status_code == 409, response.text
        assert facts(p) == before
        assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0


def test_ltx_nonce_and_attempt_rollback_together(pilot):
    p = pilot
    with TestClient(p.app, raise_server_exceptions=False) as client:
        proof = witness(p, issue(client, p))
        before = facts(p)
        # 05. Force a real SQLite write failure AFTER signature verification.
        p.db.execute("CREATE TRIGGER fixture_abort_ltx_attempt BEFORE INSERT ON production_attempts "
                     "BEGIN SELECT RAISE(ABORT, 'fixture attempt write failure'); END")
        assert client.post(p.root + "/ltx-claim", json=proof.model_dump(mode="json")).status_code != 200
        assert facts(p) == before
        assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0
        p.db.execute("DROP TRIGGER fixture_abort_ltx_attempt")
        response = client.post(p.root + "/ltx-claim", json=proof.model_dump(mode="json"))
        assert response.status_code == 200, response.text


@pytest.mark.parametrize("mutation", ["token", "attempt", "intent", "key", "approval", "snapshot", "witness", "expiry"])
def test_ltx_current_lease_rechecks_before_vendor_post_and_renewal(pilot, mutation):
    p = pilot
    with TestClient(p.app) as client:
        proof = witness(p, issue(client, p))
        claim = client.post(p.root + "/ltx-claim", json=proof.model_dump(mode="json"))
        assert claim.status_code == 200, claim.text
        data = claim.json()
        lease = {key: data[key] for key in (
            "executor_id", "lease_token", "production_attempt_id",
            "plan_digest", "vendor_intent_digest",
        )}
        # 06. Rechecking and extending a lease never consumes a new nonce
        #     or increases the first-attempt budget.
        before = facts(p)
        checked = client.post(p.root + "/ltx-lease/recheck", json=lease)
        assert checked.status_code == 200, checked.text
        assert checked.json()["production_attempt_id"] == data["production_attempt_id"]
        assert facts(p) == before
        heartbeat = client.post(p.root + "/ltx-lease/heartbeat", json=lease)
        assert heartbeat.status_code == 200, heartbeat.text
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1
        assert client.post(p.root + "/heartbeat", json={
            "executor_id": lease["executor_id"], "lease_token": lease["lease_token"],
        }).status_code == 409
        if mutation == "token":
            lease["lease_token"] = "forged-legacy-token"
        elif mutation == "attempt":
            lease["production_attempt_id"] = str(uuid4())
        elif mutation == "intent":
            lease["vendor_intent_digest"] = "0"*64
        elif mutation == "key":
            p.db.execute("UPDATE production_worker_keys SET revoked_at=?",
                         (datetime.now(UTC).isoformat(),))
        elif mutation == "approval":
            p.registration.revoke(
                p.receipt.approval_id, request_digest=p.receipt.approval_request_digest,
                reason="fixture revoke after claim",
            )
        elif mutation == "snapshot":
            p.db.execute("UPDATE production_tasks SET task_plan_json='{}'")
        elif mutation == "witness":
            p.db.execute("UPDATE production_worker_challenges SET admitted_witness_json='{}'")
        else:
            p.db.execute("UPDATE production_jobs SET lease_expires_at=?",
                         ((datetime.now(UTC)-timedelta(seconds=1)).isoformat(),))
        before = facts(p)
        for route in ("/ltx-lease/recheck", "/ltx-lease/heartbeat"):
            assert client.post(p.root + route, json=lease).status_code == 409
        assert facts(p) == before
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1


def test_ltx_live_snapshot_check_is_read_only_and_revocable(pilot):
    p = pilot
    body = {"plan_digest": p.plan.digest(), "vendor_intent_digest": vendor_intent_digest(p.plan)}
    with TestClient(p.app) as client:
        before = facts(p)
        route = p.root + "/ltx-reference/check"
        response = client.post(route, json=body)
        assert response.status_code == 200, response.text
        assert response.json()["plan"] == p.plan.model_dump(mode="json")
        assert response.json()["schema_version"] == "production.ltx.reference_check.v1"
        assert client.post(route, json=dict(body, vendor_intent_digest="f"*64)).status_code == 409
        assert client.post(route, json=dict(body, plan_digest="f"*64)).status_code == 409
        assert facts(p) == before
        assert p.db.scalar("SELECT COUNT(*) FROM production_worker_challenges") == 0
        p.registration.revoke(
            p.receipt.approval_id, request_digest=p.receipt.approval_request_digest,
            reason="fixture revoke",
        )
        assert client.post(route, json=body).status_code == 409
        assert client.get(p.root + "/ltx-plan").status_code == 200
        assert facts(p) == before


def test_ltx_vendor_binding_is_exact_idempotent_and_not_media_success(pilot):
    p = pilot
    with TestClient(p.app) as client:
        proof = witness(p, issue(client, p))
        response = client.post(p.root + "/ltx-claim", json=proof.model_dump(mode="json"))
        assert response.status_code == 200, response.text
        data = response.json()
        lease = {key: data[key] for key in (
            "executor_id", "lease_token", "production_attempt_id",
            "plan_digest", "vendor_intent_digest",
        )}
        generation, asset = str(uuid4()), str(uuid4())
        body = dict(lease, generation_id=generation, start_frame_asset_id=asset)
        route = p.root + "/ltx-vendor/bind"
        assert client.post(route, json=dict(body, lease_token="wrong")).status_code == 409
        assert client.post(route, json=dict(body, production_attempt_id=str(uuid4()))).status_code == 409
        receipt = client.post(route, json=body)
        assert receipt.status_code == 200, receipt.text
        assert receipt.json()["generation_id"] == generation
        before = facts(p)
        assert client.post(route, json=body).json() == receipt.json()
        assert client.post(route, json=dict(body, generation_id=str(uuid4()))).status_code == 409
        assert client.post(route, json=dict(body, start_frame_asset_id=str(uuid4()))).status_code == 409
        assert facts(p) == before
        row = p.db.fetchone("SELECT * FROM production_attempts")
        assert row["ltx_generation_id"] == generation and row["ltx_start_frame_asset_id"] == asset
        assert row["status"] == "Running" and row["comfy_prompt_id"] is None
        assert client.post(p.root + "/ltx-lease/recheck", json=lease).status_code == 200
        p.registration.revoke(
            p.receipt.approval_id, request_digest=p.receipt.approval_request_digest,
            reason="fixture revoke",
        )
        assert client.post(route, json=body).status_code == 409


@pytest.mark.parametrize("pilot", [None, "shot-a", "shot-b", "shot-t"], indirect=True)
def test_ltx_candidate_settles_one_shot_without_certifying_a_film(pilot):
    p = pilot
    with TestClient(p.app) as client:
        proof = witness(p, issue(client, p))
        claim = client.post(p.root + "/ltx-claim", json=proof.model_dump(mode="json"))
        assert claim.status_code == 200, claim.text
        data = claim.json()
        lease = {key: data[key] for key in (
            "executor_id", "lease_token", "production_attempt_id", "plan_digest", "vendor_intent_digest",
        )}
        generation, asset, video = (str(uuid4()) for _ in range(3))
        binding = dict(lease, generation_id=generation, start_frame_asset_id=asset)
        body = dict(binding, video_asset_id=video,
                    output_relpath=f"PicotooPet/ltx/{p.job.production_job_id}/{p.plan.production_task_id}/{generation}-video-{video}.mp4",
                    output_sha256="a"*64, output_bytes=12345, mime_type="video/mp4",
                    width=720, height=1280, frame_count=96, fps=24, duration_ms=4000,
                    lane="local", decode_verified=True)
        route = p.root + "/ltx-candidate/result"
        # 01. No incomplete candidate can be used for assembly.
        assert client.get(route).status_code == 409
        assert client.post(route, json=body).status_code == 409
        assert client.post(p.root + "/ltx-vendor/bind", json=binding).status_code == 200
        before = facts(p)
        for change in ({"width": 1280}, {"output_relpath": "../outside.mp4"},
                       {"generation_id": str(uuid4())}, {"lease_token": "wrong"},
                       {"lane": "cloud"}, {"decode_verified": False}):
            assert client.post(route, json=dict(body, **change)).status_code in (409, 422)
            assert facts(p) == before
        result = client.post(route, json=body)
        assert result.status_code == 200, result.text
        assert result.json()["review_required"] is True and result.json()["mac_bytes_verified"] is False
        assert p.db.scalar("SELECT status FROM production_jobs") == "NeedsHuman"
        assert p.db.scalar("SELECT status FROM production_tasks") == "Succeeded"
        assert p.db.scalar("SELECT lease_token_digest FROM production_jobs") is None
        assert p.db.scalar("SELECT COUNT(*) FROM production_packages") == 0
        after = facts(p)
        # 02. Readback returns the exact committed evidence, without token,
        #     new attempt, lease or package. Repeated reads do not mutate SQL.
        observed = client.get(route)
        assert observed.status_code == 200, observed.text
        assert observed.json() == result.json()
        assert observed.headers["cache-control"] == "no-store, private"
        assert client.get(route).json() == result.json()
        assert facts(p) == after
        assert client.post(route, json=body).json() == result.json()
        assert client.post(route, json=dict(body, output_sha256="f"*64)).status_code == 409
        assert client.post(route, json=dict(body, lease_token="wrong")).status_code == 409
        assert facts(p) == after
        # 03. Stored metadata corruption cannot masquerade as an eligible clip.
        p.db.execute("UPDATE production_tasks SET output_sha256=?", ("f"*64,))
        assert client.get(route).status_code == 409
        p.db.execute("UPDATE production_tasks SET output_sha256=?", ("a"*64,))
        assert client.get(route).json() == result.json()
        assert facts(p) == after

        # 04. Reroll only this settled shot, keeping the original result.
        variant = str(uuid4())
        reroll = {
            "creative_package_id": PACKAGE, "approved_reference_id": p.receipt.approval_id,
            "selected_shot_id": p.plan.shot_id if len(p.receipt.references) == 3 else None,
            "reroll_of_job_id": p.job.production_job_id, "reroll_variant": variant,
            "idempotency_key": f"reviewed-ltx-reroll-v12-{p.job.production_job_id}-{variant}",
        }
        freeze = "/api/v1/production/jobs/v1.2/freeze"
        new = client.post(freeze, json=reroll)
        assert new.status_code == 200, new.text
        new_id = new.json()["production_job_id"]
        new_plan = load_frozen_ltx_pilot_plan(p.service, new_id)
        assert new_id != p.job.production_job_id and new_plan.seed != p.plan.seed
        assert new_plan.shot_id == p.plan.shot_id and new_plan.prompt == p.plan.prompt
        assert new_plan.reference_asset.sha256 == p.plan.reference_asset.sha256
        assert client.post(freeze, json=reroll).json() == new.json()
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1
        assert p.db.scalar("SELECT COUNT(*) FROM production_tasks") == 1
        assert p.db.scalar("SELECT COUNT(*) FROM production_jobs") == 2
        assert client.get(route).json() == result.json()
        assert client.post(freeze, json=dict(reroll, selected_shot_id="unrelated")).status_code == 409
        p.registration.revoke(p.receipt.approval_id, request_digest=p.receipt.approval_request_digest,
                              reason="fixture revoke")
        assert client.post(freeze, json=reroll).status_code == 409
        assert p.db.scalar("SELECT COUNT(*) FROM production_jobs") == 2


# ── Restart recovery: the in-memory lease token is lost when the Windows
# ── process restarts. The same paired key may re-admit the SAME attempt
# ── after the old lease expires. Never a new attempt or a new render.

def _claim(client, p):
    claim = client.post(p.root + "/ltx-claim", json=witness(p, issue(client, p)).model_dump(mode="json"))
    assert claim.status_code == 200, claim.text
    data = claim.json()
    return {key: data[key] for key in (
        "executor_id", "lease_token", "production_attempt_id", "plan_digest", "vendor_intent_digest")}


def _expire(p):
    p.db.execute("UPDATE production_jobs SET lease_expires_at=?",
                 ((datetime.now(UTC) - timedelta(seconds=1)).isoformat(),))


def issue_recovery(client, p):
    body = {"worker_key_id": p.key, "executor_id": p.executor, "plan_digest": p.plan.digest()}
    response = client.post(p.root + "/ltx-recovery-challenge", json=body)
    assert response.status_code == 200, response.text
    assert response.json()["schema_version"] == "production.ltx.recovery_challenge.v1"
    return response.json()


def recovery_witness(p, challenge, generation, asset, **changes):
    from picotoopet_core.production.ltx_admission import LtxRecoveryWitnessV12
    now = datetime.now(UTC)
    draft = LtxRecoveryWitnessV12.model_validate({
        "worker_key_id": p.key, "executor_id": p.executor,
        "production_job_id": p.job.production_job_id, "plan_digest": p.plan.digest(),
        "vendor_intent_digest": vendor_intent_digest(p.plan),
        "generation_id": generation, "start_frame_asset_id": asset,
        "issued_at": now, "expires_at": now + timedelta(seconds=15), "nonce": challenge["nonce"],
        "worker_executable_sha256": "b"*64, "signature": "1"*128,
    })
    draft = draft.model_copy(update=changes)
    return draft.model_copy(update={"signature": p.private.sign(draft.signed_payload()).hex()})


def test_ltx_recovery_payload_is_a_distinct_signature_domain():
    from picotoopet_core.production.ltx_admission import LtxRecoveryWitnessV12
    stamp = datetime(2026, 12, 3, 17, 0, 0, 123456, tzinfo=UTC)
    proof = LtxRecoveryWitnessV12.model_validate({
        "worker_key_id": "wk-" + "a"*40, "executor_id": "windows-production-wla",
        "production_job_id": "fd1f082b-c265-4986-a4af-f797793e67a6", "plan_digest": "1"*64,
        "vendor_intent_digest": "2"*64, "generation_id": "8251325d-0000-4000-8000-000000000001",
        "start_frame_asset_id": "c80ea104-0000-4000-8000-000000000002",
        "issued_at": stamp, "expires_at": stamp + timedelta(seconds=15), "nonce": "3"*64,
        "worker_executable_sha256": "4"*64, "signature": "5"*128,
    })
    # 01. Frozen byte contract shared with the Windows encoder.
    assert proof.signed_payload() == (
        b"picotoopet.production.ltx.recovery_witness.v1\n"
        b'{"algorithm":"ed25519","executor_id":"windows-production-wla",'
        b'"expires_at":"2026-12-03T17:00:15.123456Z",'
        b'"generation_id":"8251325d-0000-4000-8000-000000000001",'
        b'"issued_at":"2026-12-03T17:00:00.123456Z","nonce":"' + b"3"*64 + b'",'
        b'"plan_digest":"' + b"1"*64 + b'",'
        b'"production_job_id":"fd1f082b-c265-4986-a4af-f797793e67a6",'
        b'"schema_version":"production.ltx.recovery_witness.v1",'
        b'"start_frame_asset_id":"c80ea104-0000-4000-8000-000000000002",'
        b'"vendor_intent_digest":"' + b"2"*64 + b'",'
        b'"worker_executable_sha256":"' + b"4"*64 + b'","worker_key_id":"wk-' + b"a"*40 + b'"}')
    with pytest.raises(ValueError):
        LtxRecoveryWitnessV12.model_validate(dict(proof.model_dump(mode="json"), generation_id="8251325D-0000-4000-8000-000000000001"))


@pytest.mark.parametrize("bound", [True, False])
def test_ltx_restart_recovery_rotates_lease_for_the_same_attempt(pilot, bound):
    p = pilot
    with TestClient(p.app) as client:
        lease = _claim(client, p)
        generation, asset = str(uuid4()), str(uuid4())
        binding = dict(lease, generation_id=generation, start_frame_asset_id=asset)
        if bound:
            assert client.post(p.root + "/ltx-vendor/bind", json=binding).status_code == 200
        body = {"worker_key_id": p.key, "executor_id": p.executor, "plan_digest": p.plan.digest()}
        # 01. A live lease belongs to a running process: no takeover.
        assert client.post(p.root + "/ltx-recovery-challenge", json=body).status_code == 409
        _expire(p)
        assert client.post(p.root + "/ltx-lease/recheck", json=lease).status_code == 409
        # 02. The first-claim route stays closed to an already-claimed job.
        assert client.post(p.root + "/ltx-worker-challenge", json=body).status_code == 409
        challenge = issue_recovery(client, p)
        before = facts(p)
        route = p.root + "/ltx-recover"
        for bad in (
            recovery_witness(p, challenge, str(uuid4()) if bound else generation, asset if bound else str(uuid4()))
            if bound else None,
            recovery_witness(p, challenge, generation, asset, vendor_intent_digest="f"*64),
            recovery_witness(p, challenge, generation, asset).model_copy(update={"signature": "2"*128}),
        ):
            if bad is None:
                continue
            assert client.post(route, json=bad.model_dump(mode="json")).status_code == 409
            assert facts(p) == before
        # A first-claim witness is not a recovery witness.
        assert client.post(route, json=witness(p, challenge).model_dump(mode="json")).status_code == 422
        proof = recovery_witness(p, challenge, generation, asset)
        recovered = client.post(route, json=proof.model_dump(mode="json"))
        assert recovered.status_code == 200, recovered.text
        data = recovered.json()
        assert data["schema_version"] == "production.ltx.recovery.v1"
        assert data["production_attempt_id"] == lease["production_attempt_id"]
        assert data["plan"] == p.plan.model_dump(mode="json")
        assert data["generation_id"] == generation and data["start_frame_asset_id"] == asset
        assert data["lease_token"] != lease["lease_token"]
        assert p.db.scalar("SELECT COUNT(*) FROM production_attempts") == 1
        assert p.db.scalar("SELECT COUNT(*) FROM production_tasks") == 1
        assert p.db.scalar("SELECT status FROM production_jobs") == "Rendering"
        # 03. Replay of the consumed nonce cannot rotate again.
        assert client.post(route, json=proof.model_dump(mode="json")).status_code == 409
        # 04. The old token is dead; the new one drives the normal settlement.
        assert client.post(p.root + "/ltx-lease/heartbeat", json=lease).status_code == 409
        renewed = dict(lease, lease_token=data["lease_token"])
        assert client.post(p.root + "/ltx-lease/heartbeat", json=renewed).status_code == 200
        rebind = dict(renewed, generation_id=generation, start_frame_asset_id=asset)
        assert client.post(p.root + "/ltx-vendor/bind", json=rebind).status_code == 200
        video = str(uuid4())
        result = client.post(p.root + "/ltx-candidate/result", json=dict(
            rebind, video_asset_id=video,
            output_relpath=f"PicotooPet/ltx/{p.job.production_job_id}/{p.plan.production_task_id}/{generation}-video-{video}.mp4",
            output_sha256="a"*64, output_bytes=489713, mime_type="video/mp4",
            width=704, height=1280, frame_count=97, fps=24, duration_ms=4042,
            lane="local", decode_verified=True))
        assert result.status_code == 200, result.text
        assert client.get(p.root + "/ltx-candidate/result").json() == result.json()
        # 05. A settled job is not recoverable.
        assert client.post(p.root + "/ltx-recovery-challenge", json=body).status_code == 409


@pytest.mark.parametrize("case", ["untouched", "other_executor", "revoked_key", "approval", "settled_attempt"])
def test_ltx_recovery_refuses_anything_but_an_expired_signed_reservation(pilot, case):
    p = pilot
    with TestClient(p.app) as client:
        body = {"worker_key_id": p.key, "executor_id": p.executor, "plan_digest": p.plan.digest()}
        if case != "untouched":
            _claim(client, p)
            _expire(p)
        if case == "other_executor":
            p.db.execute("UPDATE production_jobs SET lease_executor_id='someone-else'")
        elif case == "revoked_key":
            p.db.execute("UPDATE production_worker_keys SET revoked_at=?", (datetime.now(UTC).isoformat(),))
        elif case == "approval":
            p.registration.revoke(p.receipt.approval_id, request_digest=p.receipt.approval_request_digest,
                                  reason="fixture revoke")
        elif case == "settled_attempt":
            p.db.execute("UPDATE production_attempts SET status='Succeeded'")
        before = facts(p)
        assert client.post(p.root + "/ltx-recovery-challenge", json=body).status_code == 409
        assert facts(p) == before


def test_owner_ltx_consent_outlives_its_decision_window_but_not_revocation(pilot, monkeypatch):
    # Owner decision (2026-12-03): once the Owner approves an LTX shot batch,
    # consent stays valid until explicitly revoked. The request TTL only
    # bounds how long a PENDING request may be decided.
    p = pilot
    with TestClient(p.app) as client:
        lease = _claim(client, p)
        generation, asset = str(uuid4()), str(uuid4())
        assert client.post(p.root + "/ltx-vendor/bind", json=dict(
            lease, generation_id=generation, start_frame_asset_id=asset)).status_code == 200
        _expire(p)
        # The approval row (and its request digest) is immutable; only the
        # consent check's clock moves two days past the decision window.
        from picotoopet_core.production import reference_assets

        class Later(datetime):
            @classmethod
            def now(cls, tz=None):
                return datetime.now(tz) + timedelta(days=2)
        monkeypatch.setattr(reference_assets, "datetime", Later)
        row = p.db.fetchone("SELECT expires_at FROM approvals WHERE approval_id=?", (p.receipt.approval_id,))
        assert datetime.fromisoformat(row["expires_at"]) <= Later.now(UTC)
        body = {"plan_digest": p.plan.digest(), "vendor_intent_digest": vendor_intent_digest(p.plan)}
        checked = client.post(p.root + "/ltx-reference/check", json=body)
        assert checked.status_code == 200, checked.text
        challenge = issue_recovery(client, p)
        recovered = client.post(p.root + "/ltx-recover", json=recovery_witness(
            p, challenge, generation, asset).model_dump(mode="json"))
        assert recovered.status_code == 200, recovered.text
        renewed = dict(lease, lease_token=recovered.json()["lease_token"])
        assert client.post(p.root + "/ltx-lease/heartbeat", json=renewed).status_code == 200
        p.registration.revoke(p.receipt.approval_id, request_digest=p.receipt.approval_request_digest,
                              reason="fixture revoke")
        assert client.post(p.root + "/ltx-lease/heartbeat", json=renewed).status_code == 409
        assert client.post(p.root + "/ltx-reference/check", json=body).status_code == 409
