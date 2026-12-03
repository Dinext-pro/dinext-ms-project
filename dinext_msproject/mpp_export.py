"""Manifests accepted by the native MPP writers."""

import json
from uuid import UUID, uuid5

from dinext_msproject import mpp_import, mpp_schedule
from dinext_msproject.exchange import ExchangeError, _uuid, _valid_line


def draft_manifest(revision_id: str, tasks: list[tuple[str, str]]) -> str:
    if (
        not 1 <= len(tasks) <= 5000
        or len({task_id for task_id, _ in tasks}) != len(tasks)
        or any(not _valid_line(title) for _, title in tasks)
    ):
        raise ExchangeError("unsupported_draft_tasks", 422)
    revision = UUID(revision_id)
    return json.dumps({
        "schemaVersion": 1,
        "kind": "draft",
        "revisionId": str(revision),
        "tasks": [{"taskId": str(uuid5(revision, task_id)), "name": title} for task_id, title in tasks],
    }, ensure_ascii=False, separators=(",", ":"))


def schedule_manifest(revision_id: str, snapshot: dict) -> str:
    # The snapshot comes from the validated, permission-checked schedule revision.
    model, tasks, positions = mpp_import._model(snapshot)
    _, _, issues = mpp_schedule.projection(snapshot, tasks, positions, mpp_import._date)
    start, finish = (mpp_import._date(snapshot[key]) for key in ("projectStart", "projectFinish"))
    if (not tasks or issues or start is None or finish is None or start > finish or not _exportable_graph(model)
            or any(not _exportable_task(task) for task in tasks.values())):
        raise ExchangeError("unsupported_export_schedule", 422)
    try:
        return json.dumps({
            "schemaVersion": 1,
            "kind": "schedule",
            "revisionId": _uuid(revision_id),
            "snapshot": snapshot,
        }, ensure_ascii=False, separators=(",", ":"), allow_nan=False)
    except ValueError as error:
        raise ExchangeError("invalid_mpp_extraction", 422) from error


def _exportable_graph(model: dict) -> bool:
    links = model["dependencies"]
    unique_edges = {(row["fromUniqueId"], row["toUniqueId"]) for row in links}
    assignments = model["assignments"]
    unique_assignments = {(row["taskUniqueId"], row["resourceUniqueId"]) for row in assignments}
    return (len(unique_edges) == len(links) and len(unique_assignments) == len(assignments)
            and all(1440 not in (row["finish1"], row["finish2"]) for row in model["weekdays"])
            and all(shift["finishMinute"] != 1440 for row in model["exceptions"] for shift in row["shifts"]))


def _exportable_task(task: dict) -> bool:
    constraint = task["constraint"]
    kind = constraint["type"]
    schedule = task["schedule"]
    if (not _valid_line(task["wbs"]) or task["outlineLevel"] > 32767
            or (task["milestone"] and schedule["durationMinutes"] != 0)):
        return False
    if task["summary"]:
        return all(value is None for value in (task["type"], task["effortDriven"], kind))
    return (type(task["effortDriven"]) is bool and type(kind) is int and 0 <= kind <= 7
            and (kind < 2 or constraint["date"] is not None))
