"""Explicit P0 dynamic motion proposal, on the existing Video Bible contract.

Only the motion semantics are deterministic. User-authored spatial descriptions
are not physical measurements, verified reference images or Owner approval.
No task, package, production job or GPU authority is created here.
"""
from __future__ import annotations

from enum import StrEnum
from typing import TYPE_CHECKING, Annotated, Literal

from pydantic import BaseModel, ConfigDict, Field, model_validator

from .models import CreativeScriptResult
from .state_spine import canonical_sha256
from .video_bible import (
    ArcBeat,
    BeatRole,
    CameraMovement,
    CameraRules,
    COMPOSED_SCENE_MAX_CHARS,
    Featured,
    Handoff,
    NegativeConcept,
    DynamicPetOnlyVideoBibleDraft,
    CompiledSceneSpec,
    SceneSpec,
    ShotBible,
    SubjectIdentity,
)

if TYPE_CHECKING:
    from picotoopet_core.domain.storypack import StoryPackV1

DYNAMIC_PET_POLICY = "dynamic-pet-feeding-v1.0.0"
DYNAMIC_WAITING_POLICY = "dynamic-pet-waiting-v1.0.0"
DYNAMIC_POLICIES = frozenset({DYNAMIC_PET_POLICY, DYNAMIC_WAITING_POLICY})
# StoryPack geometry -> Creative output profile. Portrait (Owner decision 2026-11-30)
# matches the verified FLUX runner (864x1536) and LTX validation (704x1280).
DYNAMIC_OUTPUT_PROFILES = {
    "p0_landscape": "video.landscape.v1",
    "design_portrait": "video.vertical.v1",
}
_BoundedPhrase = Annotated[str, Field(min_length=1, max_length=80)]


class _Strict(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, str_strip_whitespace=True)


class MotionEvent(StrEnum):
    NOTICE_BOWL = "NOTICE_BOWL"
    APPROACH_BOWL = "APPROACH_BOWL"
    BEGIN_EATING = "BEGIN_EATING"


class MotionFraming(StrEnum):
    WIDE = "wide full-body shot"
    MEDIUM = "medium full-body shot"
    CLOSE = "close shot of muzzle and bowl"


class MotionShot(_Strict):
    shot_id: str = Field(pattern=r"^[A-Za-z0-9][A-Za-z0-9_-]*$", max_length=80)
    event: MotionEvent
    framing: MotionFraming


class DynamicFeedingV1(_Strict):
    """Explicit authored motion choices, separate from the legacy static policy."""

    policy: Literal["dynamic-pet-feeding-v1.0.0"] = DYNAMIC_PET_POLICY
    # 01a. Explicit data projection, not a new story or event policy. Missing
    #      values must remain absent from every historical serialized digest.
    state_profile: Literal["authored-v1"] | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )
    start_location: _BoundedPhrase
    bowl_location: _BoundedPhrase
    support_surface: _BoundedPhrase
    bowl_description: _BoundedPhrase
    screen_direction: Literal["LEFT_TO_RIGHT", "RIGHT_TO_LEFT"]
    shots: tuple[MotionShot, ...] = Field(min_length=3, max_length=3)

    @model_validator(mode="after")
    def check_motion(self) -> DynamicFeedingV1:
        if [s.event for s in self.shots] != list(MotionEvent):
            raise ValueError("DYNAMIC_EVENT_ORDER_INVALID")
        if len({s.shot_id.casefold() for s in self.shots}) != 3:
            raise ValueError("DYNAMIC_SHOT_ID_DUPLICATE")
        if len({s.framing for s in self.shots}) != 3:
            raise ValueError("DYNAMIC_FRAMING_PROGRESSION_REQUIRED")
        if self.shots[1].framing is MotionFraming.CLOSE:
            raise ValueError("DYNAMIC_APPROACH_REQUIRES_BODY_IN_FRAME")
        if self.start_location.casefold() == self.bowl_location.casefold():
            raise ValueError("DYNAMIC_APPROACH_REQUIRES_DISTINCT_LOCATIONS")
        if any("\n" in v or "\r" in v for v in (
            self.start_location, self.bowl_location,
            self.support_surface, self.bowl_description,
        )):
            raise ValueError("DYNAMIC_SPATIAL_PHRASE_INVALID")
        return self


# 05. A separate vocabulary leaves the original feeding model and digest unchanged.
class WaitingEvent(StrEnum):
    SNIFF_EMPTY_BOWL = "SNIFF_EMPTY_BOWL"
    LOOK_UP_DISAPPOINTED = "LOOK_UP_DISAPPOINTED"
    SIT_AND_WAIT = "SIT_AND_WAIT"


class WaitingShot(_Strict):
    shot_id: str = Field(pattern=r"^[A-Za-z0-9][A-Za-z0-9_-]*$", max_length=80)
    event: WaitingEvent
    framing: MotionFraming


# 05a. Explicit opt-in; never reinterpret an existing waiting Goal or its digest.
WAITING_BOWL_REACH_PROFILE = "bowl-reach-v2"
WAITING_BOWL_REACH_START = "immediately right of the bowl, within muzzle reach"


class DynamicWaitingV1(_Strict):
    policy: Literal["dynamic-pet-waiting-v1.0.0"]
    state_profile: Literal["bowl-reach-v2", "authored-v1"] | None = Field(
        default=None, exclude_if=lambda value: value is None,
    )
    start_location: _BoundedPhrase
    bowl_location: _BoundedPhrase
    support_surface: _BoundedPhrase
    bowl_description: _BoundedPhrase
    screen_direction: Literal["LEFT_TO_RIGHT", "RIGHT_TO_LEFT"]
    shots: tuple[WaitingShot, ...] = Field(min_length=3, max_length=3)

    @model_validator(mode="after")
    def check_motion(self) -> DynamicWaitingV1:
        # 05b. A stationary sniff requires a reachable bowl, not a contradictory
        #      distant start. Legacy packs retain their original semantics.
        if (self.state_profile == WAITING_BOWL_REACH_PROFILE
                and self.start_location != WAITING_BOWL_REACH_START):
            raise ValueError("DYNAMIC_WAITING_BOWL_REACH_START_REQUIRED")
        if [s.event for s in self.shots] != list(WaitingEvent):
            raise ValueError("DYNAMIC_WAITING_EVENT_ORDER_INVALID")
        if len({s.shot_id.casefold() for s in self.shots}) != 3:
            raise ValueError("DYNAMIC_SHOT_ID_DUPLICATE")
        if len({s.framing for s in self.shots}) != 1 or self.shots[0].framing is MotionFraming.CLOSE:
            raise ValueError("DYNAMIC_WAITING_FIXED_FULL_BODY_REQUIRED")
        if any("\n" in v or "\r" in v for v in (
            self.start_location, self.bowl_location, self.support_surface, self.bowl_description,
        )):
            raise ValueError("DYNAMIC_SPATIAL_PHRASE_INVALID")
        return self


DynamicMotion = DynamicFeedingV1 | DynamicWaitingV1


class WaitingState(_Strict):
    state_id: Literal["S0", "S1", "S2", "S3"]
    location: Literal["START"] = "START"
    posture: Literal["STANDING", "STANDING_HEAD_LOWERED", "SITTING"]
    gaze: Literal["ON_BOWL", "TOWARD_RAILING"]
    feeding: Literal["NOT_EATING"] = "NOT_EATING"
    bowl_state: Literal["EMPTY_STATIONARY"] = "EMPTY_STATIONARY"


def _waiting_states() -> tuple[WaitingState, ...]:
    # 06. Same floor position, same empty bowl, explicit posture and gaze handoffs.
    return (
        WaitingState(state_id="S0", posture="STANDING", gaze="ON_BOWL"),
        WaitingState(state_id="S1", posture="STANDING_HEAD_LOWERED", gaze="ON_BOWL"),
        WaitingState(state_id="S2", posture="STANDING", gaze="TOWARD_RAILING"),
        WaitingState(state_id="S3", posture="SITTING", gaze="TOWARD_RAILING"),
    )


def _waiting_state_text(state: WaitingState, motion: DynamicWaitingV1) -> str:
    if motion.state_profile == WAITING_BOWL_REACH_PROFILE:
        # 06a. Separate fixed body position, head placement and gaze. Keep
        #      each boundary identical across the two adjacent shots.
        pose = {
            "S0": "standing, head angled down toward bowl, eyes on bowl, ears upright",
            "S1": "standing, head lowered over bowl, nose just above rim, eyes on bowl",
            "S2": "standing, head raised toward offscreen railing, inner brows lifted, mouth corners slightly down, ears half lowered",
            "S3": "sitting, looking upward toward offscreen railing, ears upright",
        }[state.state_id]
        return f"{motion.start_location}; {pose}; empty bowl stationary"
    # 06b. Preserve the legacy text byte-for-byte for already frozen Goals.
    posture = {
        "STANDING": "standing", "STANDING_HEAD_LOWERED": "standing, nose just above bowl rim",
        "SITTING": "sitting",
    }[state.posture]
    gaze = "looking at the bowl" if state.gaze == "ON_BOWL" else "looking toward the offscreen railing side"
    ears = {"S0": "ears upright", "S1": "ears upright", "S2": "ears half lowered", "S3": "ears upright"}[state.state_id]
    return f"{posture} at {motion.start_location}, {gaze}, {ears}; empty bowl stationary"


def _waiting_action(event: WaitingEvent, motion: DynamicWaitingV1) -> str:
    if motion.state_profile == WAITING_BOWL_REACH_PROFILE:
        # 06c. One dominant action per shot; no step, bowl movement or eating.
        return {
            WaitingEvent.SNIFF_EMPTY_BOWL: "the pet lowers its head further to sniff just above the empty bowl rim, eyes on bowl, paws planted",
            WaitingEvent.LOOK_UP_DISAPPOINTED: "the pet slowly raises its head toward the railing side, inner brows lift, mouth corners lower slightly, ears half lowered, paws planted",
            WaitingEvent.SIT_AND_WAIT: "the pet sits in place and looks upward, ears perk, tail makes one floor sweep",
        }[event]
    return {
        WaitingEvent.SNIFF_EMPTY_BOWL: "the pet lowers its head to sniff the empty bowl, paws planted",
        WaitingEvent.LOOK_UP_DISAPPOINTED: "the pet slowly raises its head toward the railing side, ears drooping, paws planted",
        WaitingEvent.SIT_AND_WAIT: "the pet sits in place and looks upward, ears perk, tail makes one floor sweep",
    }[event]


class MotionState(_Strict):
    state_id: Literal["S0", "S1", "S2", "S3"]
    location: Literal["START", "AT_BOWL"]
    posture: Literal["STANDING", "STANDING_HEAD_LOWERED"]
    gaze: Literal["NOT_ON_BOWL", "ON_BOWL"]
    feeding: Literal["NOT_EATING", "EATING"]


# 01. Core owns these state mutations; no model may independently rewrite handoffs.
def _states() -> tuple[MotionState, ...]:
    return (
        MotionState(state_id="S0", location="START", posture="STANDING",
                    gaze="NOT_ON_BOWL", feeding="NOT_EATING"),
        MotionState(state_id="S1", location="START", posture="STANDING",
                    gaze="ON_BOWL", feeding="NOT_EATING"),
        MotionState(state_id="S2", location="AT_BOWL", posture="STANDING",
                    gaze="ON_BOWL", feeding="NOT_EATING"),
        MotionState(state_id="S3", location="AT_BOWL", posture="STANDING_HEAD_LOWERED",
                    gaze="ON_BOWL", feeding="EATING"),
    )


def _state_text(state: MotionState, motion: DynamicFeedingV1) -> str:
    location = motion.start_location if state.location == "START" else motion.bowl_location
    posture = "standing, head lowered" if state.posture == "STANDING_HEAD_LOWERED" else "standing"
    gaze = "looking at the bowl" if state.gaze == "ON_BOWL" else "looking away from the bowl"
    feeding = "eating" if state.feeding == "EATING" else "not eating"
    return f"{posture} at {location}, {gaze}, {feeding}"


def _action_text(event: MotionEvent, motion: DynamicFeedingV1) -> str:
    # 02. One dominant action per shot; don't ask the renderer to teleport or
    #     combine walking, sitting, and eating into a single four-second task.
    if event is MotionEvent.NOTICE_BOWL:
        return "the pet turns its gaze toward the bowl while staying in place"
    if event is MotionEvent.APPROACH_BOWL:
        direction = (
            "left to right" if motion.screen_direction == "LEFT_TO_RIGHT" else "right to left"
        )
        return f"the pet walks {direction} toward the stationary bowl across the support surface"
    return "the pet takes its first bites from the stationary bowl"


def build_dynamic_motion_proposal(pack: StoryPackV1) -> dict:
    """Return a deterministic review candidate; preserve authored text alongside it."""
    motion = pack.dynamic_motion
    if motion is None:
        raise ValueError("DYNAMIC_MOTION_NOT_SELECTED")
    if (
        pack.output_profile not in DYNAMIC_OUTPUT_PROFILES
        or len(pack.shots) != 3
        or pack.supporting_character_refs
        or pack.additional_scene_refs
        or pack.style_ref is None
        or [item.shot_id for item in motion.shots] != [item.id for item in pack.shots]
        or any(
            item.cast_refs not in (None, [pack.character_ref])
            or item.scene_ref not in (None, pack.scene_ref)
            or (index > 0 and item.handoff != "continuous")
            for index, item in enumerate(pack.shots)
        )
    ):
        raise ValueError("DYNAMIC_STORY_P0_SCOPE_INVALID")

    waiting = isinstance(motion, DynamicWaitingV1)
    if waiting and pack.output_profile != "design_portrait":
        raise ValueError("DYNAMIC_WAITING_PORTRAIT_REQUIRED")
    states = _waiting_states() if waiting else _states()
    authored = motion.state_profile == "authored-v1"
    shots = []
    for index, (source, choice) in enumerate(zip(pack.shots, motion.shots, strict=True)):
        # 03a. The reviewed StoryPack already owns these three fields. Reuse
        #      its continuity contract and the existing Bible text budgets.
        if authored:
            opening, action, closing = (
                source.state_in.strip(), source.action.strip(), source.state_out.strip(),
            )
            if any(not text or len(text) > limit or any(ord(ch) < 32 for ch in text)
                   for text, limit in ((opening, 300), (action, 400), (closing, 300))):
                raise ValueError("DYNAMIC_AUTHORED_STATE_INVALID")
            if shots and shots[-1]["closing_state"] != opening:
                raise ValueError("DYNAMIC_AUTHORED_HANDOFF_INVALID")
        else:
            # Preserve the exact legacy projection for all existing digests.
            opening = (_waiting_state_text(states[index], motion)
                       if waiting else _state_text(states[index], motion))
            action = (_waiting_action(choice.event, motion)
                      if waiting else _action_text(choice.event, motion))
            closing = (_waiting_state_text(states[index + 1], motion)
                       if waiting else _state_text(states[index + 1], motion))
        shots.append({
            "shot_id": source.id,
            "event": choice.event.value,
            "framing": choice.framing.value,
            "opening_state": opening,
            "visible_action": action,
            "closing_state": closing,
            "source_action": source.action,
            "source_state_in": source.state_in,
            "source_state_out": source.state_out,
            "source_because": source.because,
            "duration_seconds": 4,
        })
    document = {
        "policy": motion.policy,
        "storypack_sha256": canonical_sha256(pack.model_dump(mode="json")),
        "motion": motion.model_dump(mode="json"),
        "states": [state.model_dump(mode="json") for state in states],
        "shots": shots,
    }
    # 03. A changing typed state is only a *planned* payoff; no visual claim.
    return {
        **document,
        "motion_digest": canonical_sha256(document),
        "status": "DYNAMIC_PROPOSAL_REQUIRES_OWNER_REVIEW",
        "planned_payoff": ("EMPTY_BOWL_TO_SEATED_WAITING" if waiting
                           else "START_NOT_EATING_TO_AT_BOWL_EATING"),
        "owner_approved": False,
        "can_queue": False,
        "gpu_post_authorized": False,
    }


def compose_dynamic_environment(
    environment: str, accessories: list[str], motion: DynamicMotion,
) -> str:
    """Lossless projection of the reviewed scene and authored spatial anchors."""
    text = (
        f"{environment}; {motion.bowl_description} fixed at "
        f"{motion.bowl_location} on {motion.support_surface}"
    )
    if isinstance(motion, DynamicWaitingV1):
        text += "; bowl empty throughout, same locked low camera, no extra objects"
    if accessories:
        text += "; accessories: " + ", ".join(accessories)
    if len(text) > COMPOSED_SCENE_MAX_CHARS:
        raise ValueError("CREATIVE_DYNAMIC_SCENE_PROJECTION_TOO_LONG")
    return text


def bind_dynamic_bible_proposal(
    pack: StoryPackV1,
    script: CreativeScriptResult,
    subject: SubjectIdentity,
    scene: SceneSpec | CompiledSceneSpec,
) -> DynamicPetOnlyVideoBibleDraft:
    """Project to the existing Bible draft; deliberately impossible to auto-pass.

    Identity/scene text must eventually be resolved from canonical structured
    Owner evidence. This pure draft adapter is not an owner review or executor.
    """
    review = build_dynamic_motion_proposal(pack)
    motion = pack.dynamic_motion
    if motion is None:
        raise ValueError("DYNAMIC_MOTION_NOT_SELECTED")
    if (
        subject.kind != "PET"
        or len(script.beats) != 3
        or script.target_duration_seconds != 12
        or any(beat.duration_seconds != 4 for beat in script.beats)
        or script.cta_beat_id != script.beats[-1].beat_id
    ):
        raise ValueError("DYNAMIC_SCRIPT_SCOPE_INVALID")

    # 04. Reuse the one existing Bible -> ShotPlan projection, not a render engine.
    shots = [
        ShotBible(
            shot_id=item["shot_id"], beat_id=beat.beat_id, order=index + 1,
            scene_id=scene.scene_id, duration_seconds=4,
            featured=[Featured.SUBJECT],
            opening_state=item["opening_state"], visible_action=item["visible_action"],
            closing_state=item["closing_state"], camera_framing=item["framing"],
            camera_movement=CameraMovement.STATIC,
            handoff_to_next=Handoff.CONTINUOUS,
        )
        for index, (item, beat) in enumerate(zip(review["shots"], script.beats, strict=True))
    ]
    return DynamicPetOnlyVideoBibleDraft(
        subject=subject,
        # Preserve the original short-scene type and exact bytes; only the
        # deterministic compiled branch needs the expanded scene bound.
        scenes=[scene],
        camera_rules=CameraRules(
            screen_direction=motion.screen_direction,
            allowed_movements=[CameraMovement.STATIC],
        ),
        continuity_anchors=[
            f"fixed bowl appearance: {motion.bowl_description}",
            f"fixed bowl position: {motion.bowl_location}",
            f"fixed support surface: {motion.support_surface}",
            "same pet identity, lighting and scene throughout",
        ],
        global_continuity_notes=[
            f"dynamic_motion_digest={review['motion_digest']}",
            *(["dynamic_camera_policy=waiting_fixed_full_body"] if isinstance(motion, DynamicWaitingV1) else []),
        ],
        arc=[ArcBeat(beat_id=beat.beat_id, role=role) for beat, role in zip(
            script.beats, [BeatRole.HOOK, BeatRole.DEMO, BeatRole.CTA], strict=True
        )],
        shots=shots,
        negative_concepts=[
            NegativeConcept.EXTRA_LIMBS, NegativeConcept.MORPHING,
            NegativeConcept.DUPLICATED_OBJECTS,
        ],
        unverified_fields=["dynamic_owner_review", "reference_master_approval"],
        needs_human=True,
    )
