"""Manifests accepted by the native MPP writers."""

import json
from collections import defaultdict
from uuid import UUID, uuid5

from dinext_msproject import mpp_import, mpp_schedule
from dinext_msproject.exchange import ExchangeError, _uuid, _valid_line

CONTRACTOR_PROJECTION_VERSION = 1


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
    _check_export_schedule(snapshot)
    return _schedule_manifest(revision_id, "schedule", snapshot)


def contractor_schedule_manifest(revision_id: str, snapshot: dict) -> str:
    """Build a native schedule from explicitly allowed fields and release-local aliases."""
    model, tasks, positions = _check_export_schedule(snapshot)
    calendars = _calendar_aliases(snapshot["projectCalendar"], model)
    ordered_positions = sorted(positions.values(), key=lambda position: position["rowId"])
    task_ids = {row["taskUniqueId"]: index for index, row in enumerate(ordered_positions, 1)}
    resource_ids = {row["uniqueId"]: index for index, row in enumerate(model["resources"], 1)}
    exported_tasks, exported_positions = _contractor_tasks(tasks, ordered_positions, task_ids, calendars)
    projection = {
        "title": "Contractor schedule (draft)",
        **_fields(snapshot, "projectStart", "projectFinish", "scheduleFromStart"),
        "projectCalendar": calendars[snapshot["projectCalendar"]],
        "positions": exported_positions,
        "model": {
            "statusDate": model["statusDate"],
            "tasks": exported_tasks,
            "dependencies": [
                {**_fields(row, "type", "lagMinutes", "lagUnit"),
                 "fromUniqueId": task_ids[row["fromUniqueId"]], "toUniqueId": task_ids[row["toUniqueId"]]}
                for row in model["dependencies"]
            ],
            "resources": [
                {"uniqueId": index, "name": f"Resource {index}", "baseCalendar": calendars[row["baseCalendar"]]}
                for index, row in enumerate(model["resources"], 1)
            ],
            "assignments": [
                {**_fields(row, "units", "workMinutes", "actualWorkMinutes"), "uniqueId": index,
                 "taskUniqueId": task_ids[row["taskUniqueId"]], "resourceUniqueId": resource_ids[row["resourceUniqueId"]]}
                for index, row in enumerate(model["assignments"], 1)
            ],
            "weekdays": [
                {**_fields(row, "day", "working", "start1", "finish1", "start2", "finish2"),
                 "calendar": calendars[row["calendar"]]}
                for row in sorted(model["weekdays"], key=lambda row: (calendars[row["calendar"]], row["day"]))
            ],
            "exceptions": [
                {**_fields(row, "start", "finish", "type", "occurrences", "period"),
                 "calendar": calendars[row["calendar"]], "name": f"Exception {index}",
                 "shifts": [_fields(shift, "startMinute", "finishMinute") for shift in row["shifts"]]}
                for index, row in enumerate(model["exceptions"], 1)
            ],
        },
    }
    return _schedule_manifest(revision_id, "contractor-schedule", projection)


def _calendar_aliases(project_calendar: str, model: dict) -> dict[str, str]:
    names = {row["calendar"] for row in model["weekdays"]}
    referenced = {project_calendar, *(row["baseCalendar"] for row in model["resources"])}
    referenced.update(row["calendar"] for row in model["tasks"] if row["calendar"] is not None)
    # Project treats calendar names case-insensitively. Aliases must not turn an
    # ambiguous source name into two independent calendars.
    if names != referenced or len({name.casefold() for name in names}) != len(names):
        raise ExchangeError("unsupported_export_schedule", 422)
    ordered = [project_calendar, *sorted(names - {project_calendar})]
    return {name: f"Calendar {index}" for index, name in enumerate(ordered, 1)}


def _contractor_tasks(tasks: dict, positions: list[dict], task_ids: dict, calendars: dict) -> tuple[list[dict], list[dict]]:
    exported_tasks, exported_positions = [], []
    wbs_codes = {}
    sibling_counts = defaultdict(int)
    for position in positions:
        uid = position["taskUniqueId"]
        task = tasks[uid]
        parent = position["parentUniqueId"]
        sibling_counts[parent] += 1
        wbs = str(sibling_counts[parent]) if parent is None else f"{wbs_codes[parent]}.{sibling_counts[parent]}"
        wbs_codes[uid] = wbs
        index = task_ids[uid]
        exported_positions.append({"taskUniqueId": index, "rowId": index, "parentUniqueId": task_ids.get(parent)})
        exported_tasks.append({
            **_fields(task, "outlineLevel", "manual", "summary", "milestone", "type", "effortDriven"),
            "uniqueId": index,
            "name": f"Task {index}",
            "wbs": wbs,
            "calendar": calendars.get(task["calendar"]),
            "schedule": _fields(task["schedule"], "start", "finish", "durationMinutes", "critical",
                                "totalSlackMinutes", "freeSlackMinutes"),
            "baseline": _fields(task["baseline"], "start", "finish", "workMinutes"),
            "progress": _fields(task["progress"], "workMinutes", "actualWorkMinutes", "percentComplete", "percentWorkComplete"),
            "constraint": _fields(task["constraint"], "type", "date", "deadline"),
        })
    return exported_tasks, exported_positions


def _fields(row: dict, *names: str) -> dict:
    return {name: row[name] for name in names}


def _check_export_schedule(snapshot: dict) -> tuple[dict, dict[int, dict], dict[int, dict]]:
    # The snapshot comes from the validated, permission-checked schedule revision.
    model, tasks, positions = mpp_import._model(snapshot)
    _, _, issues = mpp_schedule.projection(snapshot, tasks, positions, mpp_import._date)
    start, finish = (mpp_import._date(snapshot[key]) for key in ("projectStart", "projectFinish"))
    if (not tasks or issues or start is None or finish is None or start > finish or not _exportable_graph(model)
            or not all(_whole_minute(value) for value in (snapshot["projectStart"], snapshot["projectFinish"], model["statusDate"]))
            or any(not _exportable_task(task) for task in tasks.values())):
        raise ExchangeError("unsupported_export_schedule", 422)
    return model, tasks, positions


def _whole_minute(value: str | None) -> bool:
    # _model already validated the local ISO timestamp. Check the full fraction,
    # including the seventh digit that the native client can represent.
    return value is None or (value[17:19] == "00" and not value[20:].strip("0"))


def _schedule_manifest(revision_id: str, kind: str, snapshot: dict) -> str:
    try:
        return json.dumps({
            "schemaVersion": 1,
            "kind": kind,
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
            and all(abs(row["lagMinutes"]) <= 2**31 - 1 for row in links)
            and all(1440 not in (row["finish1"], row["finish2"]) for row in model["weekdays"])
            and all(shift["finishMinute"] != 1440 for row in model["exceptions"] for shift in row["shifts"]))


def _exportable_task(task: dict) -> bool:
    constraint = task["constraint"]
    kind = constraint["type"]
    schedule = task["schedule"]
    baseline = task["baseline"]
    dates = (schedule["start"], schedule["finish"], constraint["date"], constraint["deadline"],
             baseline["start"], baseline["finish"])
    if (not _valid_line(task["wbs"]) or task["outlineLevel"] > 32767 or not all(map(_whole_minute, dates))
            or (task["milestone"] and schedule["durationMinutes"] != 0)):
        return False
    if task["summary"]:
        return all(value is None for value in (task["type"], task["effortDriven"], kind))
    return (type(task["effortDriven"]) is bool and type(kind) is int and 0 <= kind <= 7
            and (kind < 2 or constraint["date"] is not None))
