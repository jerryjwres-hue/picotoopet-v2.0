"""Synthetic prepared-project contract; no user files, live DB, worker or renderer."""

import copy
import hashlib
import importlib
import json

import pytest

MODULE = "picotoopet_core.production.prepared_project_models"


def contract():
    try:
        return importlib.import_module(MODULE)
    except ModuleNotFoundError as error:
        if error.name == MODULE:
            pytest.fail("PREPARED_PROJECT_CONTRACT_RED: model absent")
        raise


def digest_text(value):
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def raw(value):
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode()


def revision(count=19):
    shots = []
    cursor = 0
    for index in range(count):
        sid = f"Q{index + 1:02d}"
        length = 60 + (index % 3) * 10
        template, frames, roles = (
            ("first", 49, ["guide"]),
            ("first", 97, ["guide"]),
            ("first", 121, ["guide"]),
            ("first-last", 121, ["guide", "end_guide"]),
            ("audio", 65, ["guide", "voice"]),
        )[index % 5]
        shots.append({
            "shot_id": sid,
            "ordinal": index + 1,
            "start_frame": cursor,
            "end_frame": cursor + length,
            "recipe": {
                "schema": "picotoopet.local-director-shot/1",
                "request_id": f"synthetic-{count}-{sid.lower()}-r1",
                "recipe_sha256": digest_text(f"recipe:{count}:{sid}"),
                "recipe_bytes": 1512 + index,
                "dispatcher_fingerprint": digest_text(f"dispatch:{count}:{sid}"),
                "direction_sha256": digest_text(f"direction:{count}:{sid}"),
                "seed": 2**64 - 1 if index == 0 else index + 31,
                "type": template,
                "frames": frames,
                "materials": [
                    {"role": role, "sha256": digest_text(f"material:{sid}:{role}"),
                     "bytes": 132044 if role == "voice" else 40242 + index}
                    for role in roles
                ],
            },
        })
        cursor += length
    return {
        "schema": "picotoopet.prepared-director-project/1",
        "producer_profile": "production.prepared-director-comfyui.v1",
        "project_key": f"synthetic-{count}",
        "subject_key": "pet:synthetic",
        "plan_sha256": digest_text(f"authored-plan:{count}"),
        "plan_bytes": 19041,
        "fps": 24,
        "planned_frames": cursor,
        "shots": shots,
    }


def test_valid_full_projects_bind_exact_digest():
    api = contract()
    for count in (19, 28, 36):
        data = revision(count)
        # Parse the raw protocol, not a coerced caller dictionary.
        project = api.parse_prepared_project_revision(raw(data))
        assert isinstance(project, api.PreparedProjectRevision)
        assert project.model_dump(mode="json") == data
        assert isinstance(project.shots, tuple) and len(project.shots) == count
        assert isinstance(project.shots[0].recipe.materials, tuple)
        assert project.shots[0].recipe.seed == 2**64 - 1
        assert project.shots[0].recipe.frames == 49
        assert project.shots[0].end_frame == 60  # authored range != raw source budget
        assert project.shots[-1].end_frame == data["planned_frames"]
        expected = hashlib.sha256(raw(data)).hexdigest()
        assert api.canonical_project_digest(project) == expected
        # Changing input key order/whitespace does not alter the identity.
        assert api.canonical_project_digest(
            api.parse_prepared_project_revision(json.dumps(data, indent=2).encode())
        ) == expected
        with pytest.raises((ValueError, TypeError, AttributeError)):
            project.shots[0].recipe.seed = 0
    assert api.canonical_project_digest(api.parse_prepared_project_revision(raw(revision()))) == (
        "148fddacdf5a232a32124cff02726c4ff03773b8963edca48408c86782e57d01"
    )


def test_changed_selected_bytes_or_project_plan_changes_digest():
    api = contract()
    baseline = revision()
    previous = api.canonical_project_digest(api.parse_prepared_project_revision(raw(baseline)))
    mutations = (
        lambda x: x.update(plan_sha256=digest_text("changed plan")),
        lambda x: x["shots"][0]["recipe"].update(recipe_sha256=digest_text("changed recipe")),
        lambda x: x["shots"][0]["recipe"].update(request_id="new-revision-id"),
        lambda x: x["shots"][0]["recipe"].update(seed=2**64 - 2),
        lambda x: x["shots"][0]["recipe"]["materials"][0].update(sha256=digest_text("new asset")),
        lambda x: x["shots"][0]["recipe"].update(direction_sha256=digest_text("changed direction")),
        lambda x: x["shots"][0]["recipe"].update(dispatcher_fingerprint=digest_text("new fp")),
        lambda x: x["shots"][0]["recipe"]["materials"][0].update(bytes=12345),
        lambda x: x["shots"][0]["recipe"].update(frames=97),
    )
    for mutate in mutations:
        changed = copy.deepcopy(baseline)
        mutate(changed)
        parsed = api.parse_prepared_project_revision(raw(changed))
        assert api.canonical_project_digest(parsed) != previous


@pytest.mark.parametrize("mutate", [
    lambda x: x.update(schema="picotoopet.private-dry-run/1"),
    lambda x: x.update(producer_profile="production.comfyui.v1"),
    lambda x: x.update(fps=24.0),
    lambda x: x.update(fps=True),
    lambda x: x.update(fps="24"),
    lambda x: x.update(fps=25),
    lambda x: x.update(plan_sha256="F" * 64),
    lambda x: x.update(plan_sha256="f" * 64 + "\n"),
    lambda x: x.update(plan_bytes=0),
    lambda x: x.update(plan_bytes=1048577),
    lambda x: x.update(plan_bytes=True),
    lambda x: x.update(project_key="synthetic\n"),
    lambda x: x.update(project_key="../../other"),
    lambda x: x.update(project_key="synthetic\u00e9"),
    lambda x: x.update(subject_key="pet:synthetic\n"),
    lambda x: x.update(subject_key="pet:UPPER"),
    lambda x: x.update(planned_frames=2881),
    lambda x: x.update(planned_frames=70),
    lambda x: x.update(shots=[]),
    lambda x: x.update(shots=revision(37)["shots"], planned_frames=revision(37)["planned_frames"]),
    lambda x: x.update(approved=True),
    lambda x: x.update(execute=True),
    lambda x: x.update(width=576, height=1024),
    lambda x: x.update(source_path="C:/synthetic/plan.json"),
    lambda x: x["shots"][0].update(shot_id="Q01\n"),
    lambda x: x["shots"][1].update(shot_id="q01"),
    lambda x: x["shots"][1].update(shot_id="Q01"),
    lambda x: x["shots"][0].update(ordinal=True),
    lambda x: x["shots"][0].update(ordinal=2),
    lambda x: x["shots"][1].update(start_frame=59),
    lambda x: x["shots"][1].update(start_frame=61),
    lambda x: x["shots"][0].update(end_frame=0),
    lambda x: x["shots"][0].update(end_frame="60"),
    lambda x: x["shots"][0].update(approval="APPROVED"),
    lambda x: x["shots"][0]["recipe"].update(seed=-1),
    lambda x: x["shots"][0]["recipe"].update(seed=2**64),
    lambda x: x["shots"][0]["recipe"].update(seed=True),
    lambda x: x["shots"][0]["recipe"].update(seed=1.0),
    lambda x: x["shots"][0]["recipe"].update(seed="1"),
    lambda x: x["shots"][0]["recipe"].update(request_id="invalid\n"),
    lambda x: x["shots"][0]["recipe"].update(request_id="UPPER"),
    lambda x: x["shots"][1]["recipe"].update(request_id=x["shots"][0]["recipe"]["request_id"]),
    lambda x: x["shots"][1]["recipe"].update(
        recipe_sha256=x["shots"][0]["recipe"]["recipe_sha256"]
    ),
    lambda x: x["shots"][1]["recipe"].update(
        dispatcher_fingerprint=x["shots"][0]["recipe"]["dispatcher_fingerprint"]
    ),
    lambda x: x["shots"][0]["recipe"].update(recipe_bytes=16385),
    lambda x: x["shots"][0]["recipe"].update(type="arbitrary"),
    lambda x: x["shots"][0]["recipe"].update(frames=65),
    lambda x: x["shots"][0]["recipe"].update(frames=49.0),
    lambda x: x["shots"][3]["recipe"].update(frames=97),
    lambda x: x["shots"][4]["recipe"].update(frames=121),
    lambda x: x["shots"][4]["recipe"].update(materials=x["shots"][4]["recipe"]["materials"][:1]),
    lambda x: x["shots"][3]["recipe"]["materials"].reverse(),
    lambda x: x["shots"][3]["recipe"]["materials"][1].update(role="voice"),
    lambda x: x["shots"][0]["recipe"]["materials"][0].update(role="end_guide"),
    lambda x: x["shots"][0]["recipe"]["materials"][0].update(bytes=(24 << 20) + 1),
    lambda x: x["shots"][4]["recipe"]["materials"][1].update(bytes=(4 << 20) + 1),
    lambda x: x["shots"][0]["recipe"]["materials"][0].update(bytes=True),
    lambda x: x["shots"][0]["recipe"]["materials"][0].update(path="C:/synthetic/file.png"),
    lambda x: x["shots"][0]["recipe"].update(graph={}),
    lambda x: x["shots"][0]["recipe"].update(style_slot="A"),
    lambda x: x["shots"][0]["recipe"].update(direction="Untrusted arbitrary raw prompt"),
])
def test_reject_invalid_contract(mutate):
    api = contract()
    data = revision()
    mutate(data)
    with pytest.raises(ValueError):
        api.parse_prepared_project_revision(raw(data))


def test_raw_duplicate_keys_and_bound_fail_before_authority():
    api = contract()
    good = raw(revision())
    for bad in (
        good.replace(b'"fps":24', b'"fps":24,"fps":24', 1),
        good.replace(b'"role":"guide"', b'"role":"guide","role":"guide"', 1),
        good.replace(b'"fps":24', b'"fps":NaN', 1),
        good + b" " * (128 << 10),
        b"[]", b"\xff", b"{} {}",
    ):
        assert bad != good
        with pytest.raises(ValueError):
            api.parse_prepared_project_revision(bad)
