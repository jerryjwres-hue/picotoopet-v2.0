"""Local agent entrypoint: synthetic secrets and a closed HTTP transport."""
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace
from uuid import uuid4

import httpx
import pytest

from picotoopet_core.production import local_delegate as local
from picotoopet_core.security.owner_principal import OwnerCredentialConfig, OwnerReviewRegistry, owner_token_fingerprint

TOKEN = 'a' * 43
DEVICE = 'device-test-token'
BATCH = '10000000-0000-4000-8000-000000000001'
JOB = '10000000-0000-4000-8000-000000000002'


@pytest.fixture
def local_context(monkeypatch, tmp_path):
    grant = OwnerCredentialConfig(
        credential_id='agent-fixture', actor_id='agent', subject_keys=('pet:fixture',),
        token_sha256=owner_token_fingerprint(TOKEN), registry_revision=1, enabled=True,
        permissions=('production.reference.batch', 'production.keyframe.full_round'),
    )
    registry = OwnerReviewRegistry(credentials=(grant,))
    settings = SimpleNamespace(api_port=8766, api_token=DEVICE)
    monkeypatch.setenv('PICOTOO_OWNER_REVIEW_REGISTRY_FILE', str(tmp_path / 'registry.json'))
    monkeypatch.setattr(local, 'load_owner_review_registry', lambda _: registry)
    monkeypatch.setattr(local, 'read_api_token_from_keychain', lambda service: TOKEN)
    calls = []
    original_client = httpx.Client

    def response(request):
        calls.append(request)
        return httpx.Response(201, json={'reference_batch': {'approval_id': BATCH, 'status': 'Approved'},
            'production_job': {'production_job_id': JOB, 'status': 'Ready', 'plan_digest': '1'*64},
            'untrusted': TOKEN})

    def client(**kwargs):
        assert kwargs['trust_env'] is False and kwargs['follow_redirects'] is False
        return original_client(transport=httpx.MockTransport(response), **kwargs)

    monkeypatch.setattr(local.httpx, 'Client', client)
    return settings, grant, calls


@pytest.mark.parametrize("action", ["prepare-wan", "prepare-wan-staged"])
def test_prepare_uses_fixed_loopback_and_redacts_response(local_context, action):
    settings, _, calls = local_context
    result = local.invoke_local_delegate(settings, 'agent-fixture', action, {'fixture': True})
    assert result == {'approval_id': BATCH, 'approval_status': 'Approved',
                      'production_job_id': JOB, 'production_status': 'Ready', 'plan_digest': '1'*64}
    assert len(calls) == 1
    assert str(calls[0].url) == f'http://127.0.0.1:8766/api/v1/production/references/batches/delegated/{action}'
    assert calls[0].headers['Authorization'] == 'Bearer ' + TOKEN
    assert TOKEN not in str(result)


@pytest.mark.parametrize('changes', [dict(enabled=False), dict(permissions=('owner_facts.review',)),
    dict(expires_at=datetime.now(UTC)-timedelta(seconds=1))])
def test_denies_disabled_expired_wrong_permission(local_context, monkeypatch, changes):
    settings, grant, calls = local_context
    monkeypatch.setattr(local, 'load_owner_review_registry', lambda _: OwnerReviewRegistry(
        credentials=(grant.model_copy(update=changes),)))
    with pytest.raises(ValueError):
        local.invoke_local_delegate(settings, 'agent-fixture', 'prepare-wan', {})
    assert not calls


def test_denies_device_secret_or_changed_fingerprint(local_context, monkeypatch):
    settings, _, calls = local_context
    settings.api_token = TOKEN
    with pytest.raises(ValueError):
        local.invoke_local_delegate(settings, 'agent-fixture', 'prepare-wan', {})
    settings.api_token = DEVICE
    monkeypatch.setattr(local, 'read_api_token_from_keychain', lambda service: 'b'*43)
    with pytest.raises(ValueError):
        local.invoke_local_delegate(settings, 'agent-fixture', 'prepare-wan', {})
    assert not calls


def test_rejects_unconfigured_registry_and_injected_job_path(local_context, monkeypatch):
    settings, _, calls = local_context
    with pytest.raises(ValueError):
        local.invoke_local_delegate(settings, 'agent-fixture', 'approve-keyframes', {}, job_id='../escape')
    monkeypatch.delenv('PICOTOO_OWNER_REVIEW_REGISTRY_FILE')
    with pytest.raises(ValueError):
        local.invoke_local_delegate(settings, 'agent-fixture', 'prepare-wan', {})
    assert not calls


def test_keyframe_replay_uses_exact_job_endpoint(local_context, monkeypatch):
    settings, _, calls = local_context
    job_id = str(uuid4())
    # 01. Replace the existing mock with a keyframe receipt, never a real HTTP call.
    def fake(**kwargs):
        def reply(request):
            calls.append(request)
            return httpx.Response(200, json={'job_id': job_id, 'approval_id': BATCH,
                'approval_status': 'Approved', 'plan_digest': '2'*64})
        return CLIENT(transport=httpx.MockTransport(reply), **kwargs)
    monkeypatch.setattr(local.httpx, 'Client', fake)
    result = local.invoke_local_delegate(settings, 'agent-fixture', 'approve-keyframes', {}, job_id=job_id)
    assert result['job_id'] == job_id and result['approval_status'] == 'Approved'
    assert calls[0].url.path == f'/api/v1/production/keyframe-research/{job_id}/delegated-approve'


CLIENT = httpx.Client


def test_redirect_is_not_followed(local_context, monkeypatch):
    settings, _, calls = local_context
    def client(**kwargs):
        def reply(request):
            calls.append(request)
            return httpx.Response(307, headers={'Location': 'https://example.invalid/'})
        return CLIENT(transport=httpx.MockTransport(reply), **kwargs)
    monkeypatch.setattr(local.httpx, 'Client', client)
    with pytest.raises(ValueError, match='LOCAL_DELEGATE_HTTP_307'):
        local.invoke_local_delegate(settings, 'agent-fixture', 'prepare-wan', {})
    assert len(calls) == 1


def test_bounded_request_file(tmp_path):
    path = tmp_path / 'request.json'
    path.write_text('{"fixture":true}')
    assert local.read_local_delegate_request(str(path)) == {'fixture': True}
    path.write_text(' ' * (64 * 1024 + 1))
    with pytest.raises(ValueError, match='LOCAL_DELEGATE_REQUEST_TOO_LARGE'):
        local.read_local_delegate_request(str(path))
    path.write_text('[]')
    with pytest.raises(ValueError, match='LOCAL_DELEGATE_REQUEST_INVALID'):
        local.read_local_delegate_request(str(path))



@pytest.mark.parametrize("code, expected", [
    ("DELEGATED_REFERENCE_OUTPUT_MISMATCH", "DELEGATED_REFERENCE_OUTPUT_MISMATCH"),
    ("unexpected: " + TOKEN, "LOCAL_DELEGATE_HTTP_409"),
])
def test_staged_failure_exposes_only_fixed_codes(local_context, monkeypatch, code, expected):
    settings, _, calls = local_context

    def client(**kwargs):
        def reply(request):
            calls.append(request)
            return httpx.Response(409, json={"error": {"code": code, "message": TOKEN}})

        return CLIENT(transport=httpx.MockTransport(reply), **kwargs)

    monkeypatch.setattr(local.httpx, "Client", client)
    with pytest.raises(ValueError) as error:
        local.invoke_local_delegate(settings, "agent-fixture", "prepare-wan-staged", {})
    assert str(error.value) == expected
    assert TOKEN not in str(error.value)
    assert len(calls) == 1
