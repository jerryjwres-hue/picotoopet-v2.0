"""Only an Owner-committed dynamic pet story may set aside the model's own human flag."""

from __future__ import annotations

from types import SimpleNamespace

import pytest

from picotoopet_core.creative.dynamic_pet_story import DYNAMIC_PET_POLICY, DYNAMIC_WAITING_POLICY
from picotoopet_core.creative.execution import CreativeIntelligenceCoordinator
from picotoopet_core.creative.models import CreativeStageKind

helper = CreativeIntelligenceCoordinator._owner_committed_dynamic_raw
RAW = {"needs_human": True, "needs_deep_ai": True, "ideas": []}
# The trusted binding now contains the exact reviewed motion policy.
def _binding(policy, selected=None):
    return SimpleNamespace(
        dynamic_pack=SimpleNamespace(dynamic_motion=SimpleNamespace(policy=policy)),
        story_policy_opt_in=policy if selected is None else selected,
    )


DYNAMIC = _binding(DYNAMIC_PET_POLICY)
WAITING = _binding(DYNAMIC_WAITING_POLICY)


@pytest.mark.parametrize("kind", [CreativeStageKind.IDEA_RANKING, CreativeStageKind.CREATIVE_BRIEF])
@pytest.mark.parametrize("trusted", [DYNAMIC, WAITING])
def test_owner_committed_dynamic_story_clears_only_the_model_human_flag(kind, trusted):
    result = helper(kind, trusted, dict(RAW))
    assert result["needs_human"] is False
    assert result["needs_deep_ai"] is True  # other gates untouched
    assert RAW["needs_human"] is True  # input not mutated


@pytest.mark.parametrize(
    ("kind", "trusted"),
    [
        (CreativeStageKind.IDEA_RANKING, None),
        (CreativeStageKind.IDEA_RANKING, SimpleNamespace(dynamic_pack=None, story_policy_opt_in=DYNAMIC_PET_POLICY)),
        (CreativeStageKind.IDEA_RANKING, _binding(DYNAMIC_PET_POLICY, "static-pet-story-v1.0.0")),
        (CreativeStageKind.IDEA_RANKING, _binding(DYNAMIC_PET_POLICY, DYNAMIC_WAITING_POLICY)),
        (CreativeStageKind.IDEA_RANKING, _binding(DYNAMIC_WAITING_POLICY, DYNAMIC_PET_POLICY)),
        (CreativeStageKind.IDEA_RANKING, SimpleNamespace(
            dynamic_pack=SimpleNamespace(dynamic_motion=None), story_policy_opt_in=DYNAMIC_WAITING_POLICY,
        )),
        (CreativeStageKind.SCRIPT, WAITING),
        (CreativeStageKind.SCRIPT, DYNAMIC),
        (CreativeStageKind.VIDEO_BIBLE, DYNAMIC),
        (CreativeStageKind.SHOT_PLAN, DYNAMIC),
    ],
)
def test_every_other_path_keeps_the_model_human_flag(kind, trusted):
    assert helper(kind, trusted, dict(RAW))["needs_human"] is True
