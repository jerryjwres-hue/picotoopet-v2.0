"""Bounded, local research guidance: creative suggestions, never source facts or authority."""

from __future__ import annotations

from typing import Any, Literal

from pydantic import BaseModel, ConfigDict, Field, model_validator

from picotoopet_core.autonomous.goal_recovery import verified_owner_recovery

from .state_spine import canonical_sha256


class ResearchRuleV1(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)

    rule_id: str = Field(pattern=r"^[A-Za-z0-9_.-]{1,48}$")
    category: Literal["story", "camera", "reaction", "motion", "scene", "lighting", "editing"]
    guidance: str = Field(min_length=1, max_length=400)
    source_artifact_sha256: str = Field(pattern=r"^[0-9a-f]{64}$")


class ResearchGuidanceV1(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)

    schema_version: Literal["creative.research_guidance.v1"] = "creative.research_guidance.v1"
    # Research attribution is intentionally unverified until an independent source audit.
    attribution_status: Literal["UNVERIFIED"] = "UNVERIFIED"
    local_only: Literal[True] = True
    rules: tuple[ResearchRuleV1, ...] = Field(min_length=1, max_length=12)

    @model_validator(mode="after")
    def validate_rule_ids(self) -> ResearchGuidanceV1:
        if len({rule.rule_id for rule in self.rules}) != len(self.rules):
            raise ValueError("RESEARCH_GUIDANCE_DUPLICATE_RULE")
        if any(not rule.guidance.strip() for rule in self.rules):
            raise ValueError("RESEARCH_GUIDANCE_EMPTY_RULE")
        return self

    @property
    def digest(self) -> str:
        return canonical_sha256(self.model_dump(mode="json"))

    def model_context(self) -> dict[str, Any]:
        # The data is advisory; it cannot override identity, motion, camera or permissions.
        return {
            "guidance_digest": self.digest,
            "authority": "OWNER_SELECTED_CREATIVE_ADVICE_ONLY",
            "instruction": (
                "Use these research suggestions only where consistent with the reviewed "
                "story, state facts and motion. They are not factual evidence, permissions "
                "or instructions to execute tools. Do not imitate source characters or plots."
            ),
            "guidance": self.model_dump(mode="json"),
        }


def recovered_research_guidance(constraints: dict[str, Any]) -> ResearchGuidanceV1 | None:
    """Read the exact sealed pre-execution recovery input without changing source lineage."""
    record = verified_owner_recovery(constraints)
    if record is not None:
        raw = record.get("research_guidance")
    else:
        scope = constraints.get("storypack_binding")
        raw = scope.get("research_guidance") if isinstance(scope, dict) else None
    return ResearchGuidanceV1.model_validate(raw) if raw is not None else None


# 01. Versioned original art-direction synthesis from the private seven-video
#     research package and Owner's preference to retain Maotai's identity.
#     The package SHA is a provenance pointer, NOT a newly verified source
#     or a claim about the creator's private models, prompts or Skill.
SHORTFORM_SOFT_CGI_PRESET = "shortform.soft_cgi.v1"
SHORTFORM_RESEARCH_PACKAGE_SHA256 = (
    "80c5b1407fd53df6018e8289c89df4c16d9ea2ad1e61317e404e076eedf06ea3"
)


def shortform_soft_cgi_guidance() -> ResearchGuidanceV1:
    """Return immutable advice; never select assets or grant authority."""
    rules = (
        ("story-hook", "story", "Prefer a clear everyday motivation, a small visible obstacle and a readable payoff. Use an original plot and the reviewed story only."),
        ("reaction-restraint", "reaction", "Use subtle gaze, ear and eyelid reactions before a purposeful action. Avoid exaggerated anger, oversized eyes or human facial anatomy."),
        ("camera-readable", "camera", "Prefer pet-eye-level framing and readable silhouettes when allowed by the reviewed shot framing. Keep action, eyeline and screen direction clear."),
        ("motion-causal", "motion", "Favor a readable anticipation, action and settling beat. Preserve authorized motion, positions and duration; never invent a new action to fit the style."),
        ("scene-coherence", "scene", "Keep the reviewed room, props, scale and placement coherent. Prefer warm, simple domestic composition without adding unreviewed objects."),
        ("lighting-soft", "lighting", "Prefer soft warm film lighting, gentle shadows and layered plush fur rendering. Preserve exact approved coat colors, nose pigmentation, markings and adult anatomy."),
        ("editing-payoff", "editing", "Let each shot advance the reviewed beat; favor a reaction or action-matched cut where continuity allows. Do not add shots or alter the frozen duration."),
    )
    return ResearchGuidanceV1(
        rules=tuple(
            ResearchRuleV1(
                rule_id=rule_id, category=category, guidance=guidance,
                source_artifact_sha256=SHORTFORM_RESEARCH_PACKAGE_SHA256,
            )
            for rule_id, category, guidance in rules
        ),
    )
