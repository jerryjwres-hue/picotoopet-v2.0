"""Exercise standing reference authority without real credentials or GPU work."""
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace

import pytest

from picotoopet_core.security.owner_principal import OwnerCredentialConfig, OwnerReviewRegistry
from picotoopet_core.production.delegated_references import require_reference_grant

ACTOR = 'production-delegate:fixture:1:agent'
SCOPE = 'wan22.i2v.production.v1'
SOURCE = {'source_reference': 'LICENSED', 'source_digest': 'a' * 64, 'rights_scope': SCOPE}


def registry(**changes):
    # 01. A source grant is explicit evidence authorization, not inferred from generation.
    data = dict(credential_id='fixture', actor_id='agent', token_sha256='b' * 64,
                subject_keys=('pet:fixture',), permissions=('production.reference.batch',),
                registry_revision=1, enabled=True, reference_source_grants=(SOURCE,))
    data.update(changes)
    return OwnerReviewRegistry(credentials=(OwnerCredentialConfig(**data),))


def test_standing_scope_accepts_exact_source():
    require_reference_grant(registry(), ACTOR, 'pet:fixture', SCOPE, [SOURCE])


@pytest.mark.parametrize('changes', [dict(enabled=False), dict(registry_revision=2),
    dict(subject_keys=('pet:other',)), dict(permissions=('owner_facts.review',)),
    dict(reference_source_grants=()), dict(expires_at=datetime.now(UTC)-timedelta(seconds=1))])
def test_revoked_or_wrong_scope_denied(changes):
    with pytest.raises(ValueError, match='DELEGATED_REFERENCE_GRANT_INACTIVE'):
        require_reference_grant(registry(**changes), ACTOR, 'pet:fixture', SCOPE, [SOURCE])


@pytest.mark.parametrize('source', [dict(SOURCE, source_digest='c'*64),
    dict(SOURCE, source_reference='USER_SUPPLIED'), dict(SOURCE, rights_scope='ltx.desktop.local.i2v.production.v1')])
def test_no_implicit_rights_or_engine_transfer(source):
    with pytest.raises(ValueError, match='DELEGATED_REFERENCE_GRANT_INACTIVE'):
        require_reference_grant(registry(), ACTOR, 'pet:fixture', source['rights_scope'], [source])


@pytest.fixture
def batch_context(tmp_path, monkeypatch):
    # 02. Synthetic settled renderer facts, real SQLite + real immutable ZIP registration.
    import json
    from uuid import uuid4
    from picotoopet_core.config.paths import RuntimePaths
    from picotoopet_core.creative.store import CreativeArtifactStore
    from picotoopet_core.db.database import Database
    from picotoopet_core.handoffs.approvals import HandoffApprovalService
    from picotoopet_core.production.keyframe_research import KeyframeResearchRequest, KeyframeResearchService
    from picotoopet_core.production.reference_registration import DelegatedReferenceBatchRequestV1
    from picotoopet_core.queue.repository import QueueRepository
    from picotoopet_core.security.owner_principal import OwnerPrincipal
    from picotoopet_core.production import delegated_references as delegated

    db = Database(tmp_path/'core.db'); db.open(); db.apply_migrations()
    approval_service = HandoffApprovalService(db, QueueRepository(db))
    store = CreativeArtifactStore(RuntimePaths.from_root(tmp_path/'runtime'))
    goal, package, job = [str(uuid4()) for _ in range(3)]
    stamp = datetime.now(UTC).isoformat()
    hashes = {f'S0{i}': str(i)*64 for i in (1, 2, 3)}
    # 03. Use a complete renderer-neutral manifest so preparation also exercises
    #     the real Production v1.1 compiler, not only a preconstructed plan.
    profile = 'creative.content_plan.v1'
    brief = dict(schema_version='1.0', creative_profile=profile, selected_idea_id='idea-001',
                 target_audience='pet owners', customer_problem='fixture', value_proposition='fixture',
                 primary_hook='fixture', emotional_tone='playful', content_format='short video',
                 duration_min_seconds=3, duration_max_seconds=20, message_hierarchy=['story'],
                 required_source_finding_refs=['result:finding:1'],
                 required_source_evidence_ids=['reviews:key:r1'], prohibited_claims=[],
                 cta_intent='learn more', continuity_notes=[], needs_deep_ai=False, needs_human=False,
                 output_profile_id='video.landscape.v1')
    beats = [dict(beat_id=f'beat-{i}', order=i, duration_seconds=4, voiceover='fixture',
                  on_screen_text=None, visual_intent='pet movement',
                  claim_source_evidence_ids=['reviews:key:r1'], unsupported_claim=False)
             for i in range(1, 4)]
    shots = [dict(shot_id=shot, beat_id=f'beat-{i}', order=i, duration_seconds=4,
                  subject='pet', environment='room', action='moves', framing='medium shot',
                  lighting_style='soft daylight', continuity_keys=['same room'],
                  required_facts=['same pet'], source_evidence_ids=['reviews:key:r1'],
                  text_reference=None, production_notes='renderer-neutral',
                  render_intent='IMAGE_TO_VIDEO') for i, shot in enumerate(hashes, 1)]
    manifest = dict(schema_version='1.0', creative_job_id=job, creative_package_id=package,
                    project_key='goal-'+goal, creative_profile=profile, quality_outcome='PASS',
                    source_set_digest='a'*64, stage_results={
                        'creative_brief.v1': brief,
                        'script.v1': dict(schema_version='1.0', creative_profile=profile,
                            script_id='script-001', title='fixture', target_duration_seconds=12,
                            beats=beats, cta_beat_id='beat-3', warnings=[], needs_deep_ai=False,
                            needs_human=False),
                        'shot_plan.v1': dict(schema_version='1.0', creative_profile=profile,
                            shots=shots, warnings=[], needs_deep_ai=False, needs_human=False)})
    relpath, digest = store.write_creative_package(package, manifest)
    with db.transaction() as con:
        con.execute('INSERT INTO autonomous_goals(goal_id,origin,intent_type,priority_class,objective,constraints_json,budget_class,status,idempotency_key,created_at,updated_at) VALUES (?,?,?,?,?,?,?,?,?,?,?)',
                    (goal,'manual','creative','normal','fixture','{}','local','Completed','fixture-goal',stamp,stamp))
        con.execute('INSERT INTO creative_jobs(creative_job_id,project_key,creative_profile,objective_digest,source_set_digest,status,idempotency_key,created_at,updated_at) VALUES (?,?,?,?,?,?,?,?,?)',
                    (job,'goal-'+goal,'creative.content_plan.v2','b'*64,'a'*64,'creative_ready','fixture-creative',stamp,stamp))
        con.execute('INSERT INTO creative_packages VALUES (?,?,?,?,?,?,?,?)', (package,job,'a'*64,digest,relpath,json.dumps(manifest),'PASS',stamp))
        con.execute('INSERT INTO creative_goal_source_sets VALUES (?,?,?,?,?,?,?)', (job,goal,'c'*64,'d'*64,'a'*64,'{}',stamp))
    services = SimpleNamespace(database=db, approvals=approval_service, creative_store=store,
                               creative_repository=SimpleNamespace(get_package=lambda _: SimpleNamespace(creative_job_id=job),
                                                                  get_job=lambda _: SimpleNamespace()))
    monkeypatch.setattr('picotoopet_core.production.keyframe_research.verify_waiting_draft_round', lambda *_: {})
    monkeypatch.setattr('picotoopet_core.production.waiting_keyframe_draft.verify_waiting_draft_round', lambda *_: {})
    monkeypatch.setattr(delegated,'load_trusted_pet_creative_binding',lambda *_: SimpleNamespace(goal_id=goal,commitment_id='fixture',subject_key='pet:fixture'))
    monkeypatch.setattr(delegated,'_registry',registry)
    research = KeyframeResearchService(db, approval_service, services)
    frozen = KeyframeResearchRequest.model_validate(dict(experiment_id='waiting-fixture',package_sha256='e'*64,waiting_draft={'source':dict(creative_package_id=package,creative_package_sha256=digest,kit_digest='f'*64,goal_id=goal,commitment_id='fixture',motion_digest='f'*64,assets={role: dict(artifact_id=role,sha256=str(i)*64) for i,role in enumerate(('character','scene','style'),1)}), 'scope_digest':'f'*64},tasks=[dict(task_id=shot,seed=i,workflow_sha256='f'*64,positive_prompt_sha256='f'*64,negative_prompt_sha256='f'*64,assets=[dict(name='character.png',sha256='a'*64,bytes=100),dict(name='scene.png',sha256='b'*64,bytes=100)],model_sha256={'model':'c'*64}) for i,shot in enumerate(hashes,1)]))
    pending = research.register(frozen)
    approval_service.decide_for_control_center(approval_id=pending['approval_id'], decision='approve', request_digest=pending['request_digest'],idempotency_key='fixture',resolved_by='fixture',reason='synthetic CPU fixture')
    with db.transaction() as con:
        for shot,sha in hashes.items():
            task = research._task_uuid(pending['job_id'],shot)
            con.execute("UPDATE production_tasks SET status='Succeeded',attempt_count=1,comfy_prompt_id=?,output_sha256=?,output_bytes=4096,output_mime_type='image/png',output_width=864,output_height=1536 WHERE production_task_id=?",(shot,sha,task))
            con.execute('INSERT INTO production_attempts(production_attempt_id,production_job_id,production_task_id,attempt_number,executor_id,comfy_prompt_id,status,started_at,finished_at) VALUES (?,?,?,?,?,?,?,?,?)',(str(uuid4()),pending['job_id'],task,1,'fixture',shot,'Succeeded',stamp,stamp))
        con.execute("UPDATE production_jobs SET failure_code='KEYFRAME_RESEARCH_REVIEW_REQUIRED' WHERE production_job_id=?",(pending['job_id'],))
    request = DelegatedReferenceBatchRequestV1(goal_id=goal,creative_package_id=package,creative_package_digest=digest,research_job_id=pending['job_id'],selected_references=[dict(shot_id=shot,input_relative_path=f'PicotooPet/references/{sha}/{shot}.png',sha256=sha,bytes=4096,**SOURCE) for shot,sha in hashes.items()])
    principal=OwnerPrincipal(actor_id='agent',credential_id='fixture',subject_keys=('pet:fixture',),permissions=('production.reference.batch',),registry_revision=1)
    try:
        yield db, services, request, principal
    finally:
        db.close()


def test_atomic_registration_and_live_reference_verification(batch_context, monkeypatch):
    from picotoopet_core.production import delegated_references as delegated
    from picotoopet_core.production.reference_assets import ReferenceAssetIdentityV1, verify_persisted_reference_approval
    import json
    db,services,request,principal=batch_context
    receipt=delegated.register_delegated_references(services,request,principal)
    assert receipt.status=='Approved'
    row=db.fetchone('SELECT * FROM approvals WHERE approval_id=?',(receipt.approval_id,))
    assert row['resolved_by']==row['requested_by']==ACTOR
    assert json.loads(row['scope_json'])['delegated_production']['research_job_id']==request.research_job_id
    assert delegated.register_delegated_references(services,request.model_copy(update={'selected_references':list(reversed(request.selected_references))}),principal)==receipt
    assert db.scalar('SELECT COUNT(*) FROM approvals')==2
    reference=ReferenceAssetIdentityV1(schema_version='reference_asset.v1',**receipt.references[0].model_dump(),goal_id=request.goal_id,creative_job_id=json.loads(row['scope_json'])['creative_job_id'],creative_package_id=request.creative_package_id,creative_package_digest=request.creative_package_digest,production_job_id='future-job',production_task_id='future-task',rights_scope=SCOPE,approval_id=receipt.approval_id,approval_request_digest=receipt.approval_request_digest)
    verify_persisted_reference_approval(db,reference)
    monkeypatch.setattr(delegated,'_registry',lambda:registry(enabled=False))
    with pytest.raises(ValueError,match='DELEGATED_REFERENCE_GRANT_INACTIVE'):
        verify_persisted_reference_approval(db,reference)
    assert db.scalar('SELECT COUNT(*) FROM production_jobs')==1


def test_changed_output_unlicensed_and_wrong_engine_leave_no_batch(batch_context):
    from picotoopet_core.production import delegated_references as delegated
    db,services,request,principal=batch_context
    first=request.selected_references[0]
    for changes in ({'sha256':'9'*64,'input_relative_path':f"PicotooPet/references/{'9'*64}/S01.png"}, {'source_digest':'9'*64}):
        changed=request.model_copy(update={'selected_references':[first.model_copy(update=changes),*request.selected_references[1:]]})
        with pytest.raises(ValueError):
            delegated.register_delegated_references(services,changed,principal)
    other=request.model_copy(update={'selected_references':[x.model_copy(update={'rights_scope':'ltx.desktop.local.i2v.production.v1'}) for x in request.selected_references]})
    with pytest.raises(ValueError):
        delegated.register_delegated_references(services,other,principal)
    assert db.scalar('SELECT COUNT(*) FROM approvals')==1


def test_delegated_http_requires_independent_local_authority(batch_context, monkeypatch):
    from fastapi import FastAPI
    from fastapi.testclient import TestClient
    from picotoopet_core.api.errors import install_error_handlers
    from picotoopet_core.api.routes.reference_registration import delegated_router
    from picotoopet_core.security.owner_principal import owner_token_fingerprint
    from picotoopet_core.production import delegated_references as delegated
    db,services,request,_=batch_context
    token='a'*43
    device='fixture-device-not-owner'
    grant=registry(token_sha256=owner_token_fingerprint(token))
    services.settings=SimpleNamespace(api_token=device,owner_review_registry=grant)
    monkeypatch.delenv('PICOTOO_OWNER_REVIEW_REGISTRY_FILE',raising=False)
    monkeypatch.setattr(delegated,'_registry',lambda:grant)
    app=FastAPI(); app.state.services=services
    app.include_router(delegated_router,prefix='/api/v1'); install_error_handlers(app)
    local=TestClient(app,client=('127.0.0.1',12345))
    remote=TestClient(app,client=('192.0.2.1',12345))
    route='/api/v1/production/references/batches/delegated'
    body=request.model_dump(mode='json')
    assert local.post(route,json=body).status_code==401
    assert local.post(route,json=body,headers={'Authorization':f'Bearer {device}'}).status_code==403
    assert remote.post(route,json=body,headers={'Authorization':f'Bearer {token}'}).status_code==403
    assert local.post(route,json=body|{'user_confirms_preview_and_rights':True},headers={'Authorization':f'Bearer {token}'}).status_code==422
    assert db.scalar('SELECT COUNT(*) FROM approvals')==1
    reply=local.post(route,json=body,headers={'Authorization':f'Bearer {token}'})
    assert reply.status_code==201,reply.text
    assert reply.json()['status']=='Approved'
    assert db.scalar('SELECT COUNT(*) FROM approvals')==2


def test_one_delegated_batch_only_one_full_plan_key(batch_context):
    from picotoopet_core.production import delegated_references as delegated
    db,services,request,principal=batch_context
    receipt=delegated.register_delegated_references(services,request,principal)
    row=db.fetchone('SELECT * FROM approvals WHERE approval_id=?',(receipt.approval_id,))
    refs={ref.shot_id:(ref.model_dump(),row) for ref in receipt.references}
    key='delegated-wan-v11-'+receipt.approval_id+'-'+receipt.approval_request_digest
    plan=SimpleNamespace(approved_reference_ids=[receipt.approval_id],pilot_first_shot=False,idempotency_key=key)
    delegated.require_delegated_plan_key(refs,plan)
    plan.idempotency_key='another-plan'
    with pytest.raises(ValueError,match='DELEGATED_REFERENCE_PLAN_KEY_REQUIRED'):
        delegated.require_delegated_plan_key(refs,plan)
    plan.idempotency_key=key; plan.pilot_first_shot=True
    with pytest.raises(ValueError,match='DELEGATED_REFERENCE_FULL_PLAN_REQUIRED'):
        delegated.require_delegated_plan_key(refs,plan)


@pytest.fixture
def wan_plan_context(batch_context):
    """Real persisted v1.1 Plan/Task identity; synthetic rendered source facts only."""
    import json
    from uuid import uuid4

    from picotoopet_core.production import delegated_references as delegated
    from picotoopet_core.production.profile import I2V_WORKFLOW_ID
    from picotoopet_core.production.repository import ProductionRepository
    from picotoopet_core.production.service import ProductionService
    from picotoopet_core.production.versioned_plan import ProductionPlanV11

    db, services, request, principal = batch_context
    receipt = delegated.register_delegated_references(services, request, principal)
    scope = json.loads(db.fetchone('SELECT scope_json FROM approvals WHERE approval_id=?',
                                   (receipt.approval_id,))['scope_json'])
    repository = ProductionRepository(db)
    job_id = str(uuid4())
    key = f'delegated-wan-v11-{receipt.approval_id}-{receipt.approval_request_digest}'
    tasks = []
    for order, ref in enumerate(receipt.references, 1):
        task_id = str(uuid4())
        identity = dict(ref.model_dump(), schema_version='reference_asset.v1',
                        goal_id=request.goal_id, creative_job_id=scope['creative_job_id'],
                        creative_package_id=request.creative_package_id,
                        creative_package_digest=request.creative_package_digest,
                        production_job_id=job_id, production_task_id=task_id,
                        rights_scope=SCOPE, approval_id=receipt.approval_id,
                        approval_request_digest=receipt.approval_request_digest)
        tasks.append(dict(production_task_id=task_id, shot_id=ref.shot_id, order=order,
                          render_intent='IMAGE_TO_VIDEO', execution_disposition='Executable',
                          workflow_id=I2V_WORKFLOW_ID, positive_prompt='fixture',
                          negative_prompt_policy_id='wan22.safe-negative.v1', seed=order,
                          width=480, height=832, fps=24, frame_count=97,
                          target_duration_ms=4000, trusted_input_asset_ref=ref.input_relative_path,
                          reference_asset=identity))
    plan = ProductionPlanV11(schema_version='1.1', production_profile='production.comfyui.v1',
                            production_job_id=job_id, creative_package_id=request.creative_package_id,
                            creative_package_digest=request.creative_package_digest,
                            project_key='goal-'+request.goal_id, output_profile_id='video.vertical.v1',
                            target_runtime_ms=12000, tasks=tasks)
    repository.create_job(production_job_id=job_id, creative_package_id=plan.creative_package_id,
                          creative_package_digest=plan.creative_package_digest, project_key=plan.project_key,
                          production_profile=plan.production_profile, idempotency_key=key)
    repository.save_plan(job_id, plan, ProductionService._digest(plan.model_dump(mode='json')))
    # 01. Source facts were synthetic in the shared batch fixture. Keep the real
    #     repository/plan/approval/rights audit; no claim or renderer is mocked as PASS.
    production = SimpleNamespace(repository=repository, _creative_package_by_id=lambda _: object(),
                                 _verify_dynamic_reference_scope=lambda _: True)
    return db, production, job_id, receipt


def test_delegated_wan_admission_is_read_only_and_revocable(wan_plan_context, monkeypatch):
    from picotoopet_core.production import delegated_references as delegated

    db, production, job_id, receipt = wan_plan_context
    changes_before = db.connection.total_changes
    result = delegated.read_delegated_wan_admission(production, job_id)
    assert result.production_job_id == job_id
    assert result.plan_digest == production.repository.get_job(job_id).plan_digest
    assert result.approval_id == receipt.approval_id
    assert result.approval_request_digest == receipt.approval_request_digest
    assert delegated.read_delegated_wan_admission(production, job_id) == result
    assert db.connection.total_changes == changes_before
    assert db.scalar('SELECT COUNT(*) FROM production_attempts WHERE production_job_id=?', (job_id,)) == 0
    monkeypatch.setattr(delegated, '_registry', lambda: registry(enabled=False))
    with pytest.raises(ValueError, match='DELEGATED_REFERENCE_GRANT_INACTIVE'):
        delegated.read_delegated_wan_admission(production, job_id)


@pytest.mark.parametrize('mutation, code', [
    ("UPDATE production_jobs SET idempotency_key='fake-delegated-key' WHERE production_job_id=?",
     'DELEGATED_WAN_REFERENCE_SCOPE_INVALID'),
    ("UPDATE production_jobs SET status='Cancelled' WHERE production_job_id=?",
     'DELEGATED_WAN_FULL_PLAN_REQUIRED'),
    ("UPDATE production_tasks SET attempt_count=2 WHERE production_job_id=?",
     'DELEGATED_WAN_FULL_PLAN_REQUIRED'),
    ("UPDATE production_jobs SET plan_digest='bad' WHERE production_job_id=?",
     'PRODUCTION_V11_PLAN_IDENTITY_MISMATCH'),
])
def test_delegated_wan_admission_rejects_conflicting_plan(wan_plan_context, mutation, code):
    from picotoopet_core.production import delegated_references as delegated

    db, production, job_id, _ = wan_plan_context
    with db.transaction() as connection:
        connection.execute(mutation, (job_id,))
    with pytest.raises(ValueError, match=code):
        delegated.read_delegated_wan_admission(production, job_id)


def test_delegated_wan_admission_uses_existing_device_auth(wan_plan_context):
    from fastapi import FastAPI
    from fastapi.testclient import TestClient
    from picotoopet_core.api.errors import install_error_handlers
    from picotoopet_core.api.routes.production import router

    db, production, job_id, receipt = wan_plan_context
    app = FastAPI()
    device = 'synthetic-paired-device-token'
    app.state.services = SimpleNamespace(production=production, settings=SimpleNamespace(api_token=device))
    app.include_router(router, prefix='/api/v1')
    install_error_handlers(app)
    client = TestClient(app)
    route = f'/api/v1/production/jobs/{job_id}/delegated-wan-admission'
    before = db.connection.total_changes
    assert client.get(route).status_code == 401
    response = client.get(route, headers={'Authorization': f'Bearer {device}'})
    assert response.status_code == 200, response.text
    assert response.headers['Cache-Control'] == 'no-store, private'
    assert response.json()['approval_id'] == receipt.approval_id
    assert db.connection.total_changes == before


def test_goal_projection_tracks_exact_delegated_plan_not_older_research(wan_plan_context):
    """An older production job coexists with the new delegated video plan."""
    from picotoopet_core.autonomous.video_continuation import GoalVideoContinuationService

    db, production, job_id, receipt = wan_plan_context
    job = production.repository.get_job(job_id)
    import json
    scope = json.loads(db.fetchone(
        'SELECT scope_json FROM approvals WHERE approval_id=?', (receipt.approval_id,),
    )['scope_json'])
    service = GoalVideoContinuationService(
        database=db, handoffs=SimpleNamespace(), creative=SimpleNamespace(),
        production=production,
    )
    # 01. Persist an additional older production identity for this same package.
    from uuid import uuid4
    production.repository.create_job(
        production_job_id=str(uuid4()), creative_package_id=job.creative_package_id,
        creative_package_digest=job.creative_package_digest, project_key=job.project_key,
        production_profile=job.production_profile, idempotency_key='older-video-fixture',
    )
    assert db.scalar('SELECT COUNT(*) FROM production_jobs WHERE creative_package_id=?',
                     (job.creative_package_id,)) == 2
    args = (scope['goal_id'], scope['creative_job_id'],
            job.creative_package_id, job.creative_package_digest)
    before = db.connection.total_changes
    result = service._production_projection(*args)
    assert result['production_job_id'] == job_id
    assert result['status'] == 'Ready'
    assert service._production_projection(*args)['production_job_id'] == job_id
    assert db.connection.total_changes == before


def test_goal_projection_waits_for_exact_plan_and_retains_history(wan_plan_context, monkeypatch):
    import json

    from picotoopet_core.autonomous.video_continuation import (
        GoalVideoContinuationService, GoalVideoContinuationStateError,
    )
    from picotoopet_core.production import delegated_references as delegated

    db, production, job_id, receipt = wan_plan_context
    job = production.repository.get_job(job_id)
    scope = json.loads(db.fetchone(
        'SELECT scope_json FROM approvals WHERE approval_id=?', (receipt.approval_id,),
    )['scope_json'])
    service = GoalVideoContinuationService(
        database=db, handoffs=SimpleNamespace(), creative=SimpleNamespace(),
        production=production,
    )
    args = (scope['goal_id'], scope['creative_job_id'],
            job.creative_package_id, job.creative_package_digest)
    # 02. A different idempotency key cannot be silently selected.
    with db.transaction() as conn:
        conn.execute("UPDATE production_jobs SET idempotency_key='unrelated' WHERE production_job_id=?",
                     (job_id,))
    assert service._production_projection(*args) is None
    with db.transaction() as conn:
        conn.execute("UPDATE production_jobs SET idempotency_key=?, plan_digest=NULL WHERE production_job_id=?",
                     (job.idempotency_key, job_id))
    assert service._production_projection(*args) is None
    # 03. Revoking a grant blocks admission, but must not erase the historical job.
    with db.transaction() as conn:
        conn.execute("UPDATE production_jobs SET plan_digest=? WHERE production_job_id=?",
                     (job.plan_digest, job_id))
    monkeypatch.setattr(delegated, '_registry', lambda: registry(enabled=False))
    assert service._production_projection(*args)['production_job_id'] == job_id
    with pytest.raises(ValueError, match='DELEGATED_REFERENCE_GRANT_INACTIVE'):
        delegated.read_delegated_wan_admission(production, job_id)
    # 04. Reference revocation writes the revoking Owner as resolver.
    with db.transaction() as conn:
        conn.execute("UPDATE approvals SET status='Revoked',resolved_by='owner' WHERE approval_id=?",
                     (receipt.approval_id,))
    assert service._production_projection(*args)['production_job_id'] == job_id
    with pytest.raises(GoalVideoContinuationStateError, match='BATCH_IDENTITY_INVALID'):
        service._production_projection(*args[:-1], '0' * 64)


def test_prepare_wan_compiles_one_plan_from_actual_registered_batch(batch_context, monkeypatch):
    """Real SQLite, ZIP and compiler; only source/render facts are test fixtures."""
    from picotoopet_core.creative.models import CreativeJobStatus
    from picotoopet_core.production import delegated_references as delegated
    from picotoopet_core.production.repository import ProductionRepository
    from picotoopet_core.production.service import ProductionService

    db, services, request, principal = batch_context
    services.creative_repository.get_job = lambda _: SimpleNamespace(
        creative_job_id=db.fetchone(
            "SELECT creative_job_id FROM creative_packages WHERE creative_package_id=?",
            (request.creative_package_id,),
        )["creative_job_id"],
        status=CreativeJobStatus.CREATIVE_READY, project_key='goal-'+request.goal_id,
    )
    services.production = ProductionService(
        repository=ProductionRepository(db), creative_repository=services.creative_repository,
        store=SimpleNamespace(),
    )
    monkeypatch.setattr(services.production, '_verify_dynamic_reference_scope', lambda _: True)
    # 01. Resume after the original request window has elapsed. No mutation of
    #     the recorded approval, digest or live standing grant is permitted.
    from picotoopet_core.production import reference_assets
    batch = delegated.register_delegated_references(services, request, principal)

    class AfterDecisionWindow(datetime):
        @classmethod
        def now(cls, tz=None):
            return batch.expires_at + timedelta(seconds=1)

    monkeypatch.setattr(reference_assets, 'datetime', AfterDecisionWindow)
    prepared = delegated.prepare_delegated_wan(services, request, principal)
    assert prepared.reference_batch == batch
    job = prepared.production_job
    plan = services.production.get_plan(job.production_job_id)
    assert job.status.value == 'Ready'
    assert job.lease_executor_id is None
    assert plan.schema_version == '1.1' and len(plan.tasks) == 3
    assert plan.target_runtime_ms == 12000
    assert all(t.render_intent == 'IMAGE_TO_VIDEO' and t.reference_asset.approval_id == batch.approval_id
               for t in plan.tasks)
    assert delegated.prepare_delegated_wan(
        services, request.model_copy(update={'selected_references': list(reversed(request.selected_references))}),
        principal,
    ) == prepared
    assert db.scalar('SELECT COUNT(*) FROM approvals') == 2
    assert db.scalar('SELECT COUNT(*) FROM production_jobs') == 2
    assert db.scalar('SELECT COUNT(*) FROM production_attempts WHERE production_job_id=?',
                     (job.production_job_id,)) == 0
    assert delegated.read_delegated_wan_admission(
        services.production, job.production_job_id).plan_digest == job.plan_digest
    # 02. A replay with revoked standing authority must never create another job.
    monkeypatch.setattr(delegated, '_registry', lambda: registry(enabled=False))
    with pytest.raises(ValueError, match='DELEGATED_REFERENCE_GRANT_INACTIVE'):
        delegated.prepare_delegated_wan(services, request, principal)
    assert db.scalar('SELECT COUNT(*) FROM production_jobs') == 2


def test_delegated_decision_window_preserves_legacy_and_late_denials(wan_plan_context, monkeypatch):
    import json

    from picotoopet_core.production import reference_assets as refs
    from picotoopet_core.production import delegated_references as delegated

    db, production, job_id, receipt = wan_plan_context
    row = dict(db.fetchone("SELECT * FROM approvals WHERE approval_id=?", (receipt.approval_id,)))
    scope = json.loads(row["scope_json"])

    # 01. Advance only the request-window clock, not immutable persisted facts.
    class AfterDecisionWindow(datetime):
        @classmethod
        def now(cls, tz=None):
            return receipt.expires_at + timedelta(seconds=1)

    monkeypatch.setattr(refs, 'datetime', AfterDecisionWindow)
    assert refs.reference_approval_window_valid(row, scope)
    legacy = {key: value for key, value in scope.items() if key != 'delegated_production'}
    assert not refs.reference_approval_window_valid(row, legacy)
    assert not refs.reference_approval_window_valid(
        dict(row, resolved_at=(receipt.expires_at + timedelta(seconds=1)).isoformat()), scope,
    )
    assert delegated.read_delegated_wan_admission(production, job_id).approval_id == receipt.approval_id
    # 02. An expired or disabled standing grant must still stop live admission.
    monkeypatch.setattr(delegated, '_registry', lambda: registry(
        expires_at=datetime.now(UTC) - timedelta(seconds=1)))
    with pytest.raises(ValueError, match='DELEGATED_REFERENCE_GRANT_INACTIVE'):
        delegated.read_delegated_wan_admission(production, job_id)
    monkeypatch.setattr(delegated, '_registry', registry)
    with db.transaction() as conn:
        conn.execute("UPDATE approvals SET status='Revoked' WHERE approval_id=?", (receipt.approval_id,))
    with pytest.raises(ValueError, match='REFERENCE_ASSET_APPROVAL_NOT_VERIFIED'):
        delegated.read_delegated_wan_admission(production, job_id)


def test_staged_round_uses_only_bound_standing_grant_and_replays_one_plan(batch_context, monkeypatch):
    from picotoopet_core.creative.models import CreativeJobStatus
    from picotoopet_core.production import delegated_references as delegated
    from picotoopet_core.production.reference_registration import _digest
    from picotoopet_core.production.repository import ProductionRepository
    from picotoopet_core.production.service import ProductionService

    db, services, legacy_request, principal = batch_context
    payload = dict(
        schema_version="delegated_wan_staged.v1",
        research_job_id=legacy_request.research_job_id,
        creative_package_id=legacy_request.creative_package_id,
        creative_package_digest=legacy_request.creative_package_digest,
        bundle_sha256="e"*64,
        snapshots=[ref.model_dump(include={"shot_id", "input_relative_path", "sha256", "bytes"})
                   for ref in legacy_request.selected_references],
    )
    services.production = SimpleNamespace(_dynamic_scope=lambda _: {"project_id": "fixture-project"})
    request = delegated.StagedWanRoundV1.model_validate(payload)
    with pytest.raises(ValueError, match="DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE"):
        delegated.prepare_staged_wan(services, request, principal)
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 1
    scope = dict(project_id="fixture-project", waiting_assets_digest=_digest({
        role: str(i)*64 for i, role in enumerate(("character", "scene", "style"), 1)
    }))
    grant = dict(SOURCE, reusable_source_context=scope)
    monkeypatch.setattr(delegated, "_registry", lambda: registry(reference_source_grants=(grant,)))
    with pytest.raises(ValueError, match="DELEGATED_REFERENCE_GRANT_INACTIVE"):
        delegated.register_delegated_references(services, legacy_request, principal)
    services.creative_repository.get_job = lambda _: SimpleNamespace(
        creative_job_id=db.fetchone(
            "SELECT creative_job_id FROM creative_packages WHERE creative_package_id=?",
            (request.creative_package_id,),
        )["creative_job_id"],
        status=CreativeJobStatus.CREATIVE_READY, project_key="goal-"+legacy_request.goal_id,
    )
    services.production = ProductionService(
        repository=ProductionRepository(db), creative_repository=services.creative_repository,
        store=SimpleNamespace(),
    )
    monkeypatch.setattr(services.production, "_verify_dynamic_reference_scope", lambda _: True)
    monkeypatch.setattr(services.production, "_dynamic_scope", lambda _: {"project_id": "fixture-project"})
    for bad in (
        payload | {"bundle_sha256": "f"*64},
        payload | {"snapshots": [dict(payload["snapshots"][0], bytes=8192), *payload["snapshots"][1:]]},
    ):
        with pytest.raises(ValueError, match="DELEGATED_WAN_STAGED_"):
            delegated.prepare_staged_wan(services, delegated.StagedWanRoundV1.model_validate(bad), principal)
        assert db.scalar("SELECT COUNT(*) FROM approvals") == 1
    # The ordinary signed finish path historically persists the PNG SHA but
    # not all recovery-only metadata; never require a migration or fake rows.
    with db.transaction() as conn:
        conn.execute("UPDATE production_tasks SET output_bytes=NULL,output_mime_type=NULL,"
                     "output_width=NULL,output_height=NULL WHERE production_job_id=?",
                     (request.research_job_id,))
    result = delegated.prepare_staged_wan(services, request, principal)
    job = result.production_job
    assert job.status.value == "Ready" and job.lease_executor_id is None
    assert delegated.prepare_staged_wan(
        services, delegated.StagedWanRoundV1.model_validate(
            payload | {"snapshots": list(reversed(payload["snapshots"]))}), principal,
    ) == result
    assert delegated.read_delegated_wan_admission(services.production, job.production_job_id).plan_digest == job.plan_digest
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 2
    assert db.scalar("SELECT COUNT(*) FROM production_jobs") == 2
    assert db.scalar("SELECT COUNT(*) FROM production_attempts WHERE production_job_id=?",
                     (job.production_job_id,)) == 0
    monkeypatch.setattr(delegated, "_registry", registry)  # Same legacy evidence is not scope.
    with pytest.raises(ValueError, match="DELEGATED_REFERENCE_GRANT_INACTIVE"):
        delegated.read_delegated_wan_admission(services.production, job.production_job_id)


def test_reusable_scope_tracks_real_asset_bytes_not_per_goal_digests():
    from picotoopet_core.production import delegated_references as delegated

    names = ("character", "scene", "style")
    first = SimpleNamespace(assets={
        name: SimpleNamespace(sha256=str(i)*64, artifact_id=f"goal-a-{name}")
        for i, name in enumerate(names, 1)
    })
    second = SimpleNamespace(assets={
        name: SimpleNamespace(sha256=first.assets[name].sha256, artifact_id=f"goal-b-{name}")
        for name in names
    })
    one = delegated._reusable_context(first, "fixture-project")
    assert delegated._reusable_context(second, "fixture-project") == one
    assert delegated._reusable_context(second, "other-project") != one
    second.assets["scene"].sha256 = "0"*64
    assert delegated._reusable_context(second, "fixture-project") != one
    del second.assets["style"]
    with pytest.raises(ValueError, match="DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE"):
        delegated._reusable_context(second, "fixture-project")


def test_staged_http_is_loopback_only_and_never_accepts_caller_rights(batch_context, monkeypatch):
    from fastapi import FastAPI
    from fastapi.testclient import TestClient

    from picotoopet_core.api.errors import install_error_handlers
    from picotoopet_core.api.routes.reference_registration import delegated_router
    from picotoopet_core.production import delegated_references as delegated
    from picotoopet_core.security.owner_principal import owner_token_fingerprint

    db, services, request, _ = batch_context
    services.production = SimpleNamespace(_dynamic_scope=lambda _: {"project_id": "fixture-project"})
    token = "a"*43
    device = "fixture-device-not-owner"
    grant = registry(token_sha256=owner_token_fingerprint(token))
    services.settings = SimpleNamespace(api_token=device, owner_review_registry=grant)
    monkeypatch.delenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE", raising=False)
    monkeypatch.setattr(delegated, "_registry", lambda: grant)
    app = FastAPI()
    app.state.services = services
    app.include_router(delegated_router, prefix="/api/v1")
    install_error_handlers(app)
    local = TestClient(app, client=("127.0.0.1", 12345))
    remote = TestClient(app, client=("192.0.2.1", 12345))
    url = "/api/v1/production/references/batches/delegated/prepare-wan-staged"
    body = dict(
        schema_version="delegated_wan_staged.v1", research_job_id=request.research_job_id,
        creative_package_id=request.creative_package_id,
        creative_package_digest=request.creative_package_digest, bundle_sha256="e"*64,
        snapshots=[r.model_dump(include={"shot_id", "input_relative_path", "sha256", "bytes"})
                   for r in request.selected_references],
    )
    owner = {"Authorization": f"Bearer {token}"}
    assert local.post(url, json=body).status_code == 401
    assert local.post(url, json=body, headers={"Authorization": f"Bearer {device}"}).status_code == 403
    assert remote.post(url, json=body, headers=owner).status_code == 403
    assert local.post(url, json=body | {"source_digest": "a"*64}, headers=owner).status_code == 422
    denied = local.post(url, json=body, headers=owner)
    assert "DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE" in denied.text
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 1


def test_one_time_wan_frozen_round_and_live_admission(batch_context, monkeypatch):
    import hashlib

    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
    from fastapi import FastAPI
    from fastapi.testclient import TestClient

    from picotoopet_core.api.errors import install_error_handlers
    from picotoopet_core.approvals.service import ApprovalError
    from picotoopet_core.api.routes import production, reference_registration
    from picotoopet_core.creative.models import CreativeJobStatus
    from picotoopet_core.production import delegated_references as delegated
    from picotoopet_core.production.models import (
        ProductionHeartbeatRequest, ProductionTaskAttemptRequest,
    )
    from picotoopet_core.production.reference_registration import _digest
    from picotoopet_core.production.repository import ProductionRepository
    from picotoopet_core.production.service import ProductionService
    from picotoopet_core.production.versioned_plan import WorkerWitnessV11
    from picotoopet_core.security.owner_principal import owner_token_fingerprint

    db, services, request, principal = batch_context
    snapshots = [ref.model_dump(include={"shot_id", "input_relative_path", "sha256", "bytes"})
                 for ref in request.selected_references]
    staged = delegated.StagedWanRoundV1(
        schema_version="delegated_wan_staged.v1",
        research_job_id=request.research_job_id, bundle_sha256="e" * 64,
        creative_package_id=request.creative_package_id,
        creative_package_digest=request.creative_package_digest, snapshots=snapshots,
    )
    research = db.fetchone("SELECT plan_digest FROM production_jobs WHERE production_job_id=?",
                           (request.research_job_id,))
    scope = dict(
        project_id="fixture-project", subject_key="pet:fixture", goal_id=request.goal_id,
        research_job_id=request.research_job_id, research_plan_digest=research["plan_digest"],
        bundle_sha256=staged.bundle_sha256, research_scope_digest="f" * 64,
        creative_package_id=request.creative_package_id,
        creative_package_digest=request.creative_package_digest,
        waiting_assets_digest=_digest({
            role: str(i) * 64 for i, role in enumerate(("character", "scene", "style"), 1)
        }),
        snapshot_sha256_by_shot={snap["shot_id"]: snap["sha256"] for snap in snapshots},
    )
    services.creative_repository.get_job = lambda _: SimpleNamespace(
        creative_job_id=db.fetchone(
            "SELECT creative_job_id FROM creative_packages WHERE creative_package_id=?",
            (request.creative_package_id,),
        )["creative_job_id"],
        status=CreativeJobStatus.CREATIVE_READY, project_key="goal-" + request.goal_id,
    )
    services.production = ProductionService(
        repository=ProductionRepository(db), creative_repository=services.creative_repository,
        store=SimpleNamespace(),
    )
    monkeypatch.setattr(services.production, "_verify_dynamic_reference_scope", lambda _: True)
    monkeypatch.setattr(services.production, "_dynamic_scope", lambda _: {"project_id": "fixture-project"})
    until = datetime.now(UTC) + timedelta(minutes=10)
    with pytest.raises(ValueError, match="DELEGATED_WAN_SINGLE_SOURCE_UNAVAILABLE"):
        delegated.prepare_single_wan(services, staged, principal)
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 1

    grant = dict(SOURCE, one_time_source_context=scope, one_time_expires_at=until)
    owner, device = "a" * 43, "fixture-device-not-owner"
    active = registry(token_sha256=owner_token_fingerprint(owner), reference_source_grants=(grant,))
    monkeypatch.setattr(delegated, "_registry", lambda: active)
    monkeypatch.delenv("PICOTOO_OWNER_REVIEW_REGISTRY_FILE", raising=False)
    services.settings = SimpleNamespace(api_token=device, owner_review_registry=active)
    app = FastAPI()
    app.state.services = services
    app.include_router(production.router, prefix="/api/v1")
    app.include_router(reference_registration.delegated_router, prefix="/api/v1")
    install_error_handlers(app)
    local = TestClient(app, client=("127.0.0.1", 12345))
    remote = TestClient(app, client=("192.0.2.1", 12345))
    route = "/api/v1/production/references/batches/delegated/prepare-wan-once"
    payload = staged.model_dump(mode="json")
    owner_headers = {"Authorization": f"Bearer {owner}"}
    device_headers = {"Authorization": f"Bearer {device}"}
    assert local.post(route, json=payload).status_code == 401
    assert local.post(route, json=payload, headers=device_headers).status_code == 403
    assert remote.post(route, json=payload, headers=owner_headers).status_code == 403
    assert local.post(route, json=payload | {"rights_scope": SCOPE},
                      headers=owner_headers).status_code == 422
    with pytest.raises(ValueError, match="DELEGATED_WAN_STANDING_SOURCE_UNAVAILABLE"):
        delegated.prepare_staged_wan(services, staged, principal)
    with pytest.raises(ValueError, match="DELEGATED_REFERENCE_GRANT_INACTIVE"):
        delegated.prepare_delegated_wan(services, request, principal)
    with pytest.raises(ValueError, match="DELEGATED_WAN_SINGLE_SOURCE_UNAVAILABLE"):
        delegated.prepare_single_wan(services, staged.model_copy(update={
            "snapshots": [staged.snapshots[0].model_copy(update={"sha256": "f" * 64}),
                          *staged.snapshots[1:]],
        }), principal)
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 1

    created = local.post(route, json=payload, headers=owner_headers)
    assert created.status_code == 201, created.text
    result = delegated.DelegatedWanPreparationV1.model_validate(created.json())
    job = result.production_job
    root = f"/api/v1/production/jobs/{job.production_job_id}"
    legacy_get = local.get(f"{root}/delegated-wan-admission", headers=device_headers)
    assert legacy_get.status_code == 409
    assert "DELEGATED_WAN_ADMISSION_SCOPE_MISMATCH" in legacy_get.text
    denied = local.get(f"{root}/scoped-wan-admission")
    assert denied.status_code == 401
    accepted = local.get(f"{root}/scoped-wan-admission", headers=device_headers)
    assert accepted.status_code == 200 and accepted.headers["Cache-Control"] == "no-store, private"
    assert accepted.json()["scope_kind"] == "single_production"
    assert job.status.value == "Ready" and job.lease_executor_id is None
    assert delegated.prepare_single_wan(services, staged.model_copy(update={
        "snapshots": list(reversed(staged.snapshots)),
    }), principal) == result
    with pytest.raises(ValueError, match="DELEGATED_WAN_ADMISSION_SCOPE_MISMATCH"):
        delegated.read_delegated_wan_admission(services.production, job.production_job_id)
    proof = delegated.read_single_wan_admission(services.production, job.production_job_id)
    assert proof.scope_kind == "single_production" and proof.expires_at == until
    assert proof.plan_digest == job.plan_digest and proof.approval_id == result.reference_batch.approval_id
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 2
    assert db.scalar("SELECT COUNT(*) FROM production_jobs") == 2
    assert db.scalar("SELECT COUNT(*) FROM production_attempts WHERE production_job_id=?",
                     (job.production_job_id,)) == 0
    rotated = registry(reference_source_grants=(dict(grant, source_digest="8" * 64),))
    monkeypatch.setattr(delegated, "_registry", lambda: rotated)
    with pytest.raises(ApprovalError, match="REFERENCE_IDEMPOTENCY_CONFLICT"):
        delegated.prepare_single_wan(services, staged, principal)
    assert db.scalar("SELECT COUNT(*) FROM approvals") == 2
    assert db.scalar("SELECT COUNT(*) FROM production_jobs") == 2
    monkeypatch.setattr(delegated, "_registry", lambda: active)
    with db.transaction() as conn:
        conn.execute("UPDATE production_tasks SET output_sha256=? "
                     "WHERE production_job_id=? AND shot_id=?",
                     ("9" * 64, staged.research_job_id, snapshots[0]["shot_id"]))
    with pytest.raises(ValueError, match="DELEGATED_WAN_SINGLE_RESEARCH_SCOPE_CHANGED"):
        delegated.read_single_wan_admission(services.production, job.production_job_id)
    with db.transaction() as conn:
        conn.execute("UPDATE production_tasks SET output_sha256=? "
                     "WHERE production_job_id=? AND shot_id=?",
                     (snapshots[0]["sha256"], staged.research_job_id, snapshots[0]["shot_id"]))

    key = Ed25519PrivateKey.generate()
    public = key.public_key().public_bytes_raw()
    fingerprint = hashlib.sha256(public).hexdigest()
    key_id, worker = "wk-" + fingerprint[:40], "isolated-fixture-worker"
    db.execute("INSERT INTO production_worker_keys("
               "key_id,executor_id,public_key_hex,key_fingerprint,registered_by,"
               "operator_receipt_sha256,enrolled_at,trust_model) VALUES (?,?,?,?,?,?,?,?)",
               (key_id, worker, public.hex(), fingerprint, "TEST_FIXTURE_ONLY",
                "b" * 64, datetime.now(UTC).isoformat(), "OPERATOR_TRUSTED_PRIVATE_HOST_V1"))
    nonce, issued, expiry = services.production.issue_worker_challenge_v11(
        job.production_job_id, key_id, worker, job.plan_digest,
    )
    plan = services.production.get_plan(job.production_job_id)
    legacy = WorkerWitnessV11(
        worker_key_id=key_id, executor_id=worker, production_job_id=job.production_job_id,
        plan_digest=job.plan_digest, issued_at=issued, expires_at=expiry, nonce=nonce,
        worker_executable_sha256="a" * 64, journal_digest="b" * 64, journal_generation=0,
        journal_state="NO_PRIOR_POST", signature="c" * 128,
        references=[dict(
            production_task_id=task.production_task_id, shot_id=task.shot_id,
            asset_id=ref.asset_id, approval_id=ref.approval_id,
            approval_request_digest=ref.approval_request_digest,
            source_sha256=ref.sha256, source_bytes=ref.bytes,
            source_relative_path=ref.input_relative_path,
            snapshot_sha256=ref.sha256, snapshot_bytes=ref.bytes,
            snapshot_relative_path=ref.input_relative_path,
            snapshot_receipt_sha256="d" * 64, graph_digest="e" * 64,
        ) for task in plan.tasks if (ref := task.reference_asset) is not None],
    )
    legacy = legacy.model_copy(update={"signature": key.sign(legacy.signed_payload()).hex()})
    with pytest.raises(ValueError, match="PRODUCTION_V11_WITNESS_SCOPE_MISMATCH"):
        services.production.claim(job.production_job_id, worker, worker_witness=legacy)
    assert db.scalar("SELECT COUNT(*) FROM production_worker_challenges WHERE consumed_at IS NOT NULL") == 0
    scoped = WorkerWitnessV11.model_validate(legacy.model_dump() | {
        "schema_version": "production.scoped_wan.worker_witness.v1",
    })
    assert scoped.signed_payload() != legacy.signed_payload()
    scoped = scoped.model_copy(update={"signature": key.sign(scoped.signed_payload()).hex()})
    claimed = services.production.claim(job.production_job_id, worker, worker_witness=scoped)
    assert claimed.lease_token
    monkeypatch.setattr(delegated, "_registry", registry)
    with pytest.raises(ValueError, match="DELEGATED_REFERENCE_GRANT_INACTIVE"):
        services.production.heartbeat(job.production_job_id, ProductionHeartbeatRequest(
            executor_id=worker, lease_token=claimed.lease_token,
        ))
    with pytest.raises(ValueError, match="DELEGATED_REFERENCE_GRANT_INACTIVE"):
        services.production.mark_attempt(
            job.production_job_id, plan.tasks[0].production_task_id,
            ProductionTaskAttemptRequest(executor_id=worker, lease_token=claimed.lease_token),
        )
    assert db.scalar("SELECT COUNT(*) FROM production_attempts WHERE production_job_id=?",
                     (job.production_job_id,)) == 0
    monkeypatch.setattr(delegated, "_registry", lambda: registry(reference_source_grants=(
        dict(grant, one_time_expires_at=datetime.now(UTC) - timedelta(seconds=1)),)))
    with pytest.raises(ValueError, match="DELEGATED_REFERENCE_GRANT_INACTIVE"):
        delegated.read_single_wan_admission(services.production, job.production_job_id)

    monkeypatch.setattr(delegated, "_registry", lambda: active)
    target = result.reference_batch
    delegate_rights = services.approvals
    # Terminal batch revocation cannot be undone by replaying the same valid grant.
    from picotoopet_core.production.reference_registration import ReferenceRegistrationService
    ReferenceRegistrationService(db, delegate_rights, services.creative_store).revoke(
        target.approval_id, request_digest=target.approval_request_digest, reason="fixture revoke",
    )
    with pytest.raises(ValueError, match="DELEGATED_REFERENCE_NOT_APPROVED"):
        delegated.prepare_single_wan(services, staged, principal)
    assert db.scalar("SELECT COUNT(*) FROM production_jobs") == 2
