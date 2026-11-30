"""Discovery progress must expose real work rather than elapsed-time estimates."""

from __future__ import annotations

from datetime import UTC, datetime

from picotoopet_core.autonomous.discovery import ContentDiscoveryCoordinator
from picotoopet_core.autonomous.local_intelligence import (
    LocalAnalysisRequest,
    LocalAnalysisResult,
)
from picotoopet_core.domain.enums import TaskStatus
from picotoopet_core.domain.models import TaskRecord
from picotoopet_core.progress.models import ProgressUpdate
from picotoopet_core.research.models import ResearchSearchResult


class RecordingProgress:
    """In-memory recorder that implements the narrow progress reporter contract."""

    def __init__(self) -> None:
        self.updates: list[ProgressUpdate] = []

    def emit(self, update: ProgressUpdate) -> None:
        self.updates.append(update)


class SuccessfulSearch:
    def search(self, *, query: str, limit: int, timeout_seconds: int) -> ResearchSearchResult:
        return ResearchSearchResult(
            query=query,
            limit=limit,
            output=(
                '{"documents":[{"title":"hit","url":"https://example.com/',
                query,
                '"}]}',
            )[0]
            + query
            + '"}]}'
        )


class LocalScout:
    def analyze(self, request: LocalAnalysisRequest) -> LocalAnalysisResult:
        return LocalAnalysisResult(
            role=request.role,
            summary="progress test",
            confidence=0.8,
            findings=["finding"],
            recommended_actions=["action"],
            evidence_ids=request.evidence_ids,
        )


def _task() -> TaskRecord:
    now = datetime.now(UTC)
    return TaskRecord(
        task_id="task-progress",
        task_type="autonomous.discovery.v1",
        status=TaskStatus.RUNNING,
        priority=600,
        resource_tag="workflow:wf-progress",
        payload={"objective": "研究测试目标", "read_only": True, "max_candidates": 12},
        attempt_count=1,
        max_attempts=2,
        timeout_seconds=900,
        created_at=now,
        updated_at=now,
    )


def test_discovery_emits_truthful_query_progress_and_stage_transitions() -> None:
    """Four real search calls must yield 0/4 through 4/4 and bounded later stages."""

    progress = RecordingProgress()
    coordinator = ContentDiscoveryCoordinator(
        search=SuccessfulSearch(),
        local=LocalScout(),
        seed_queries=("q1", "q2", "q3", "q4"),
        progress=progress,
    )

    coordinator.handler(_task())

    search_events = [event for event in progress.updates if event.stage == "research-search"]
    assert [(event.completed, event.total) for event in search_events] == [
        (0, 4),
        (1, 4),
        (2, 4),
        (3, 4),
        (4, 4),
    ]
    assert all(event.task_id == "task-progress" for event in progress.updates)
    stages = [event.stage for event in progress.updates]
    assert stages[0] == "prepare"
    assert "local-scout" in stages
    assert stages[-1] == "discovery-complete"
    assert progress.updates[-1].completed == 1
    assert progress.updates[-1].total == 1


def test_discovery_progress_counts_failed_searches_without_stalling_sequence() -> None:
    """Every attempted query advances completed/total even when a provider call fails."""

    class PartiallyFailingSearch(SuccessfulSearch):
        def search(self, *, query: str, limit: int, timeout_seconds: int) -> ResearchSearchResult:
            from picotoopet_core.research.execution import ResearchGatewayExecutionError

            if query == "q2":
                raise ResearchGatewayExecutionError("simulated")
            return super().search(query=query, limit=limit, timeout_seconds=timeout_seconds)

    progress = RecordingProgress()
    coordinator = ContentDiscoveryCoordinator(
        search=PartiallyFailingSearch(),
        local=LocalScout(),
        seed_queries=("q1", "q2", "q3"),
        progress=progress,
    )

    coordinator.handler(_task())

    search_events = [event for event in progress.updates if event.stage == "research-search"]
    assert [(event.completed, event.total) for event in search_events] == [
        (0, 3),
        (1, 3),
        (2, 3),
        (3, 3),
    ]
    assert search_events[2].details["failed_sources"] == 1


def test_owner_bound_storypack_without_external_queries_completes_discovery() -> None:
    """Regression 2026-11-30 (Goal 9688cbd5): zero queries must not emit total=0 progress.

    A bound private-pet StoryPack uses only owner-reviewed local statements, so discovery
    performs no external search. It previously failed as DIAGNOSTIC_PAYLOAD_INVALID because
    the research-search progress event declared total=0, which the progress contract rejects.
    """

    class NoSearch:
        def search(self, **_kwargs):  # pragma: no cover - must never be called
            raise AssertionError("owner-bound StoryPack must not run external search")

    progress = RecordingProgress()
    coordinator = ContentDiscoveryCoordinator(
        search=NoSearch(),
        local=LocalScout(),
        seed_queries=("q1",),
        progress=progress,
    )
    # Exact row shape produced by _owner_evidence_for_subject for reviewed owner claims.
    owner_rows = [
        {
            "evidence_id": f"owner-{index}", "subject_key": "pet:maotai",
            "evidence_type": f"pet.owner.{kind}", "source": "owner_attestation",
            "platform": "private_mac_core", "source_url": "", "text_excerpt": "owner fact",
            "numeric_value": None, "trust_level": "D", "confidence": 0.9,
            "captured_at": "2026-11-30T19:50:00+00:00", "origin": "MANUAL",
            "claim_kind": kind, "reviewed_packet_sha256": "a" * 64,
            "photo_bytes_verified": False,
        }
        for index, kind in enumerate(("visible_identity", "visible_scene", "creative_intent"))
    ]
    coordinator._owner_evidence_for_subject = lambda subject, pinned=None: owner_rows  # type: ignore[method-assign]
    task = _task().model_copy(update={"payload": {
        "objective": "纯宠物视频，质量优先故事。明确要求3个镜头，每个镜头4秒。",
        "read_only": True, "max_candidates": 12,
        "owner_subject_key": "pet:maotai", "owner_review_packet_sha256": "a" * 64,
    }})

    result = coordinator.handler(task)

    assert result.summary["search_count"] == 0
    assert result.summary["connected_evidence_count"] == 3
    assert all(event.total is None or event.total >= 1 for event in progress.updates)
    search_events = [event for event in progress.updates if event.stage == "research-search"]
    assert [(event.completed, event.total) for event in search_events] == [(None, None)]
    assert progress.updates[-1].stage == "discovery-complete"
