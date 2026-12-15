"""Build the authorized part of the current minute schedule."""

from collections import Counter, defaultdict
from copy import deepcopy
from typing import NamedTuple

import frappe
from frappe.model import get_permitted_fields
from frappe.utils import cint

from dinext_msproject.exchange import ExchangeError, _digest
from dinext_msproject.frappe_native_export import capture_native_schedule
from dinext_msproject.frappe_schedule import (
    _RELATION_FIELDS,
    SCHEDULE_REVISION,
    TASK_FIELDS,
    _assignment_versions,
    _check_scope,
    _load_schedule_record,
    _relation_fields,
    _require_source_access,
    check_assignment_read,
    current_schedule_revision_id,
    latest_schedule_revision_id,
    table_access,
    worker_access,
)
from dinext_msproject.frappe_store import FrappeExchangeStore

_STANDARD_WORKING_WEEK = [[[480, 720], [780, 1020]] for _ in range(5)] + [[], []]
_ACTUAL_FIELDS = {"actual_time", "progress", "act_start_date", "act_end_date"}


class CurrentMppSchedule(NamedTuple):
    snapshot: dict
    accept_manual_summary: bool
    fingerprint: str
    date_only: bool = False
    return_scope: dict | None = None


def current_native_schedule(project_id: str) -> CurrentMppSchedule:
    store = FrappeExchangeStore()
    with store.write_scope(project_id):
        if frappe.db.exists(SCHEDULE_REVISION, {"project": project_id}):
            # Date-only Task fields cannot reconstruct a superseded minute schedule.
            raise ExchangeError("no_current_schedule", 409)
        source, scope, fingerprint, date_only = capture_native_schedule(store, project_id, _STANDARD_WORKING_WEEK,
                                                                         use_task_titles=True)
        positions = current_task_positions(source["positions"], scope["taskIds"])
        snapshot = _project_visible(source, {row["taskUniqueId"] for row in positions}, set(), positions=positions)
        return CurrentMppSchedule(snapshot, False, _digest([fingerprint, snapshot]), date_only,
                                  {"taskIds": scope["taskIds"]})


def current_schedule_without_matching_revision(project_id: str) -> CurrentMppSchedule:
    store = FrappeExchangeStore()
    with store.write_scope(project_id):
        revision_id = latest_schedule_revision_id(project_id, lock=True)
        if revision_id is None:
            return current_native_schedule(project_id)

        source_revision = store.revision(project_id)
        project = store.read_project(project_id, for_update=True)
        record, schedule = _load_schedule_record(project.name, revision_id, lock=True)
        _require_source_access(project, record.source_file, schedule["sourceSha256"], lock=True)
        if any(binding["kind"] == "worker" and not worker_access(binding["workerId"])
               for binding in schedule["workerBindings"].values()):
            raise ExchangeError("schedule_worker_forbidden", 403)

        task_ids = schedule["taskIds"]
        current = _check_scope(store, project, task_ids, lock=True, require_task_export=True,
                               assignment_bindings=schedule.get("assignmentBindings"),
                               allow_untracked_assignments=schedule.get("allowUntrackedAssignments") is True)
        expected = deepcopy(schedule["nativeProjection"])
        titles = {uid: row["subject"] for uid, row in current["tasks"].items()}
        for uid, title in titles.items():
            expected["tasks"][uid]["subject"] = title
        # Ordinary Task saves advance row versions. Reuse the minute calculation
        # only when the current projection differs from the source by titles alone.
        if expected != current:
            raise ExchangeError("schedule_projection_changed", 409)

        snapshot = schedule["recalculated"]
        if current_task_positions(snapshot["positions"], task_ids) != sorted(snapshot["positions"],
                                                                              key=lambda row: row["rowId"]):
            raise ExchangeError("schedule_projection_changed", 409)
        for row in snapshot["model"]["tasks"]:
            row["name"] = titles[str(row["uniqueId"])]
        return CurrentMppSchedule(snapshot, schedule.get("manualSummaryProjection") is True,
                                  _digest([source_revision, record.schedule_hash, snapshot]),
                                  return_scope=_return_scope(schedule, record.source_file))


def current_task_positions(positions: list[dict], task_ids: dict[str, str]) -> list[dict]:
    ordered = sorted(positions, key=lambda row: row["rowId"])
    if (not frappe.get_meta("Task").has_field("custom_tree_order")
            or "custom_tree_order" not in get_permitted_fields("Task", permission_type="read")):
        return ordered
    values = frappe.db.get_values("Task", {"name": ["in", list(task_ids.values())]},
                                  ["name", "custom_tree_order"], for_update=True)
    ranks = dict(values)
    children = defaultdict(list)
    for row in ordered:
        children[row["parentUniqueId"]].append(row)
    for siblings in children.values():
        siblings.sort(key=lambda row: cint(ranks.get(task_ids[str(row["taskUniqueId"])])))
    rows, pending = [], list(reversed(children[None]))
    while pending:
        row = pending.pop()
        rows.append(row)
        pending.extend(reversed(children[row["taskUniqueId"]]))
    return rows


def current_visible_schedule(project_id: str) -> CurrentMppSchedule:
    store = FrappeExchangeStore()
    with store.write_scope(project_id):
        source_revision = store.revision(project_id)
        project = store.read_project(project_id, for_update=True)
        revision_id = current_schedule_revision_id(project.name, source_revision, lock=True)
        if not revision_id:
            raise ExchangeError("no_current_schedule", 409)
        record, schedule = _load_schedule_record(project.name, revision_id, lock=True)
        if (record.source_revision != source_revision
                or schedule["nativeProjection"]["projectModified"] != str(project.modified)):
            raise ExchangeError("schedule_projection_changed", 409)
        _require_source_access(project, record.source_file, schedule["sourceSha256"], lock=True)
        readable = set(get_permitted_fields("Task", permission_type="read"))
        meta = frappe.get_meta("Task")
        if (not {*TASK_FIELDS, "expected_time", "type"} <= readable
                or not table_access(meta.get_field("depends_on"), "read", ("task",))
                or any(not table_access(meta.get_field(field), "read", _RELATION_FIELDS) for field in _relation_fields())):
            raise ExchangeError("export_scope_incomplete", 403)

        task_ids = schedule["taskIds"]
        allowed = {row.task_id for row in store.visible_tasks(project.name, task_ids=set(task_ids.values()))}
        visible = set()
        for uid, task_id in task_ids.items():
            if task_id not in allowed:
                continue
            task = frappe.get_doc("Task", task_id, for_update=True)
            if task.project == project.name and task.has_permission("read") and task.has_permission("export"):
                visible.add(int(uid))

        worker_bindings = schedule["workerBindings"]
        source = schedule["recalculated"]
        resource_ids = {row["uniqueId"] for row in source["model"]["resources"]
                        if worker_bindings.get(str(row["uniqueId"]), {}).get("kind") != "worker"
                        or worker_access(worker_bindings[str(row["uniqueId"])]["workerId"])}
        bindings = schedule.get("assignmentBindings", {})
        visible_bindings = {}
        for row in source["model"]["assignments"]:
            uid = str(row["uniqueId"])
            task_uid = row["taskUniqueId"]
            if row["resourceUniqueId"] not in resource_ids:
                visible.discard(task_uid)
            elif binding := bindings.get(uid):
                try:
                    check_assignment_read(binding["assignmentId"], expected_task_id=task_ids[str(task_uid)], lock=True)
                except ExchangeError as error:
                    if error.code != "assignment_not_accessible":
                        raise
                    visible.discard(task_uid)
                else:
                    visible_bindings[uid] = binding
        _assignment_versions(task_ids, {uid: entry for uid, entry in visible_bindings.items() if entry["taskUid"] in visible},
                             lock=True, allow_untracked=True)
        positions = current_task_positions(source["positions"], task_ids)
        complete = (visible == {int(uid) for uid in task_ids} == {row["taskUniqueId"] for row in positions}
                    and len(resource_ids) == len(source["model"]["resources"]) and _ACTUAL_FIELDS <= readable)
        snapshot = _project_visible(source, visible, resource_ids, positions=positions, preserve_full_model=complete)
        if not _ACTUAL_FIELDS <= readable:
            snapshot = _without_actuals(snapshot)
        fingerprint = _digest([source_revision, record.schedule_hash, snapshot])
        return CurrentMppSchedule(snapshot, schedule.get("manualSummaryProjection") is True, fingerprint,
                                  return_scope=_return_scope(schedule, record.source_file) if complete else None)


def _return_scope(schedule: dict, source_file: str) -> dict:
    return {"taskIds": schedule["taskIds"], "workerBindings": schedule["workerBindings"],
            "assignmentBindings": schedule.get("assignmentBindings", {}), "sourceFile": source_file,
            "sourceSha256": schedule["sourceSha256"]}


def _project_visible(source: dict, visible: set[int], resource_ids: set[int], *, positions: list[dict],
                     preserve_full_model: bool = False) -> dict:
    model = source["model"]
    parents = {row["taskUniqueId"]: row["parentUniqueId"] for row in positions}
    # An incomplete summary can expose the dates or work of a hidden child.
    excluded_summaries = set()
    for uid in parents.keys() - visible:
        parent = parents[uid]
        while parent is not None and parent not in excluded_summaries:
            excluded_summaries.add(parent)
            parent = parents[parent]
    visible = visible - excluded_summaries
    if any((row["fromUniqueId"] in visible) != (row["toUniqueId"] in visible) for row in model["dependencies"]):
        raise ExchangeError("restricted_schedule_dependency", 403)
    tasks = {row["uniqueId"]: row for row in model["tasks"]}
    positions_out, tasks_out = [], []
    numbers: Counter = Counter()
    paths = {}
    for row in positions:
        uid, parent = row["taskUniqueId"], row["parentUniqueId"]
        if uid not in visible:
            continue
        while parent is not None and parent not in visible:
            parent = parents[parent]
        numbers[parent] += 1
        path = paths.get(parent, ()) + (numbers[parent],)
        paths[uid] = path
        positions_out.append({"taskUniqueId": uid, "rowId": len(positions_out) + 1, "parentUniqueId": parent})
        tasks_out.append({**tasks[uid], "outlineLevel": len(path), "wbs": ".".join(map(str, path))})

    if preserve_full_model:
        return {**source, "title": "Project schedule", "positions": positions_out,
                "model": {**model, "tasks": tasks_out}}

    dated = [row["schedule"] for row in tasks_out if row["schedule"]["start"] and row["schedule"]["finish"]]
    if not dated:
        raise ExchangeError("export_scope_incomplete", 403)
    assignments = [row for row in model["assignments"]
                   if row["taskUniqueId"] in visible and row["resourceUniqueId"] in resource_ids]
    referenced = {row["resourceUniqueId"] for row in assignments}
    resources = [row for row in model["resources"] if row["uniqueId"] in referenced]
    calendars = {source["projectCalendar"], *(row["calendar"] for row in tasks_out),
                 *(row["baseCalendar"] for row in resources)}
    return {
        **source, "title": "Project schedule", "positions": positions_out,
        "projectStart": min(row["start"] for row in dated), "projectFinish": max(row["finish"] for row in dated),
        "model": {**model, "tasks": tasks_out, "resources": resources, "assignments": assignments,
                  "dependencies": [row for row in model["dependencies"]
                                   if {row["fromUniqueId"], row["toUniqueId"]} <= visible],
                  "weekdays": [row for row in model["weekdays"] if row["calendar"] in calendars],
                  "exceptions": [row for row in model["exceptions"] if row["calendar"] in calendars]},
    }


def _without_actuals(snapshot: dict) -> dict:
    clean = deepcopy(snapshot)
    clean["model"]["statusDate"] = None
    for task in clean["model"]["tasks"]:
        progress = task["progress"]
        progress.update(actualWorkMinutes=0, percentComplete=0, percentWorkComplete=0)
        if "actualDates" in progress:
            progress["actualDates"] = {"start": None, "finish": None}
    for assignment in clean["model"]["assignments"]:
        assignment["actualWorkMinutes"] = 0
    return clean
