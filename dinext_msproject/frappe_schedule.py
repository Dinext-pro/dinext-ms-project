"""Project representable dates and hierarchy through Task and retain the source schedule."""

import hmac
import json
from collections import Counter, defaultdict
from contextlib import nullcontext
from hashlib import sha256
from uuid import uuid4

import frappe
from frappe.model import get_permitted_fields
from frappe.model.base_document import get_controller
from frappe.model.document import Document
from frappe.utils import cint, flt, getdate

from dinext_msproject import mpp_import
from dinext_msproject.exchange import ExchangeError, TaskChanges, _digest, _uuid
from dinext_msproject.frappe_store import FrappeExchangeStore

SCHEDULE_REVISION = "MS Project Schedule Revision"
WORKLOAD_ASSIGNMENT = "Project Workload Assignment"
RELATION_TYPES = {0: "FF", 1: "FS", 2: "SF", 3: "SS"}
TASK_FIELDS = ("subject", "status", "parent_task", "is_group", "is_milestone", "exp_start_date", "exp_end_date")
_TASK_SCHEDULE_FIELDS = ("expected_time", "actual_time", "act_start_date", "act_end_date", "progress", "type")
_RELATION_FIELDS = ("predecessor", "type", "buffer_days", "is_active")
_PROJECT_SCHEDULE_FIELDS = ("expected_start_date", "expected_end_date", "actual_start_date", "actual_end_date", "holiday_list")


def worker_access(worker_id: str) -> bool:
    if not frappe.db.exists("DocType", "Worker"):
        return False
    try:
        return frappe.get_doc("Worker", worker_id).has_permission("read")
    except frappe.DoesNotExistError:
        frappe.clear_last_message()
        return False


def _day(value) -> str | None:
    return getdate(value).isoformat() if value else None


def _task_row(task) -> dict:
    return {"subject": task.subject, "start": _day(task.exp_start_date), "finish": _day(task.exp_end_date),
            "isGroup": bool(cint(task.is_group)), "isMilestone": bool(cint(task.is_milestone)),
            "parentTaskId": task.parent_task or None, "status": task.status}


def _relation_rows(task, fields: list[str]) -> list[dict]:
    return [{"field": name, "predecessor": row.predecessor, "type": row.type, "bufferDays": cint(row.buffer_days),
             "active": bool(cint(row.is_active))} for name in fields for row in task.get(name) or []]


def _relation_fields() -> list[str]:
    return sorted(field.fieldname for field in frappe.get_meta("Task").get_table_fields() if field.options == "Task Relation")


def table_access(field, permission_type: str, child_fields: tuple[str, ...]) -> bool:
    if not field:
        return False
    child = frappe.get_meta(field.options)
    available = [field, *(child.get_field(name) for name in child_fields)]
    levels = set(frappe.get_meta("Task").get_permlevel_access(permission_type=permission_type))
    return all(df and (not df.permlevel or df.permlevel in levels or frappe.session.user == "Administrator") for df in available)


def _check_scope(store: FrappeExchangeStore, project, task_ids: dict[str, str], *, lock: bool,
                 require_task_export: bool = False, frozen_export: bool = False,
                 assignment_bindings: dict | None = None, allow_untracked_assignments: bool = False,
                 expected_import: dict[str, dict] | None = None) -> dict:
    relation_fields = _relation_fields()
    readable = set(get_permitted_fields("Task", permission_type="read"))
    meta = frappe.get_meta("Task")
    fields = {*TASK_FIELDS, *_TASK_SCHEDULE_FIELDS}
    if not fields <= readable:
        raise ExchangeError("schedule_scope_incomplete", 403)
    visible = {row.task_id for row in store.visible_tasks(project.name)}
    expected = set(task_ids.values())
    if not expected <= visible or (not frozen_export and expected != visible):
        raise ExchangeError("schedule_scope_incomplete", 403)
    if not table_access(meta.get_field("depends_on"), "read", ("task",)) or any(
        not table_access(meta.get_field(field), "read", _RELATION_FIELDS) for field in relation_fields
    ):
        raise ExchangeError("schedule_scope_incomplete", 403)
    rows = {}
    for uid, task_id in sorted(task_ids.items(), key=lambda item: item[1]):
        try:
            task = frappe.get_doc("Task", task_id, for_update=lock)
        except frappe.DoesNotExistError as error:
            frappe.clear_last_message()
            raise ExchangeError("schedule_scope_incomplete", 403) from error
        if task.project != project.name or not task.has_permission("read"):
            raise ExchangeError("schedule_scope_incomplete", 403)
        if require_task_export and not task.has_permission("export"):
            raise ExchangeError("export_scope_incomplete", 403)
        if not frozen_export:
            row = _task_row(task)
            relations = _relation_rows(task, relation_fields)
            if expected_import is not None and (task.docstatus != 0 or expected_import[task_id] != {
                **row, "relations": relations,
            }):
                raise ExchangeError("native_task_changed", 422)
            rows[uid] = {"taskId": task_id, **row, "dependsOn": [entry.task for entry in task.depends_on],
                         "relations": relations,
                         "planning": {"expected_time": flt(task.expected_time), "actual_time": flt(task.actual_time),
                                      "act_start_date": _day(task.act_start_date), "act_end_date": _day(task.act_end_date),
                                      "progress": flt(task.progress), "type": task.type}}
    projection = {"projectModified": str(project.modified), "tasks": rows}
    if not frozen_export:
        versions = _assignment_versions(task_ids, assignment_bindings or {}, lock=lock,
                                        allow_untracked=allow_untracked_assignments)
        if versions:
            projection["assignments"] = versions
    return projection


def _assignment_versions(task_ids: dict[str, str], bindings: dict, *, lock: bool, allow_untracked: bool) -> dict:
    if not bindings:
        if not allow_untracked and frappe.db.exists("DocType", WORKLOAD_ASSIGNMENT) and frappe.db.exists(
            WORKLOAD_ASSIGNMENT, {"task": ["in", list(task_ids.values())]},
        ):
            raise ExchangeError("schedule_projection_changed", 409)
        return {}
    expected = {
        binding["assignmentId"]: (task_ids.get(str(binding["taskUid"])), binding["version"])
        for binding in bindings.values()
    }
    if len(expected) != len(bindings) or not frappe.db.exists("DocType", WORKLOAD_ASSIGNMENT):
        raise ExchangeError("schedule_projection_changed", 409)
    filters = {"name": ["in", sorted(expected)]} if allow_untracked else {"task": ["in", list(task_ids.values())]}
    assignments = frappe.db.get_values(WORKLOAD_ASSIGNMENT, filters, ["name", "task", "modified"],
                                        as_dict=True, order_by="name", for_update=lock, limit=len(expected) + 1)
    if {row.name: (row.task, str(row.modified)) for row in assignments} != expected:
        raise ExchangeError("schedule_projection_changed", 409)
    for row in assignments:
        check_assignment_read(row.name)
    return {uid: binding["version"] for uid, binding in bindings.items()}


def check_assignment_read(assignment_id: str, *, expected_task_id: str | None = None, lock: bool = False) -> None:
    try:
        assignment = frappe.get_doc(WORKLOAD_ASSIGNMENT, assignment_id, for_update=lock)
        assignment.check_permission("read")
        readable = set(get_permitted_fields(WORKLOAD_ASSIGNMENT, permission_type="read"))
        if ((expected_task_id is not None and assignment.task != expected_task_id)
                or not {"task", "date_from", "date_to", "wl_value"} <= readable):
            raise frappe.PermissionError
    except (frappe.DoesNotExistError, frappe.PermissionError) as error:
        frappe.clear_messages()
        raise ExchangeError("assignment_not_accessible", 403) from error


def _check_saved_assignment_access(task_ids: dict[str, str], bindings: dict, *, lock: bool) -> None:
    if bindings and not frappe.db.exists("DocType", WORKLOAD_ASSIGNMENT):
        raise ExchangeError("assignment_not_accessible", 403)
    # A saved revision pins the old values, while its assignment records must still be readable.
    for binding in sorted(bindings.values(), key=lambda entry: entry["assignmentId"]):
        task_id = task_ids.get(str(binding["taskUid"]))
        if task_id is None:
            raise ExchangeError("assignment_not_accessible", 403)
        check_assignment_read(binding["assignmentId"], expected_task_id=task_id, lock=lock)


def defer_import_task_project_update(task, method=None) -> None:
    if task.project and task.project == frappe.flags.get("mpp_import_rollup_project"):
        task.flags.from_project = True


def insert_projected_tasks(project_id: str, tasks: dict[int, dict], links: list[dict],
                           relation: dict | None) -> tuple[dict[str, str], dict[str, dict]]:
    previous = frappe.flags.get("mpp_import_rollup_project")
    frappe.flags.mpp_import_rollup_project = project_id
    try:
        ids, expected = _insert_projected_tasks(project_id, tasks, links, relation)
    finally:
        frappe.flags.mpp_import_rollup_project = previous
    if ids:
        frappe.get_doc("Project", project_id, for_update=True).update_project()
    return ids, expected


def _insert_projected_tasks(project_id: str, tasks: dict[int, dict], links: list[dict],
                            relation: dict | None) -> tuple[dict[str, str], dict[str, dict]]:
    from erpnext.projects.doctype.task.task import Task

    parent_links = defaultdict(list)
    controller = get_controller("Task")
    create_task = frappe.get_doc
    if controller.populate_depends_on is Task.populate_depends_on:
        class ImportedTask(controller):
            def populate_depends_on(self):
                if self.parent_task:
                    parent_links[self.parent_task].append((self.name, self.subject))

        create_task = ImportedTask

    ids = {}
    expected_rows = {}
    for uid, row in tasks.items():
        parent = ids.get(str(row["parentUid"]))
        task = create_task({"doctype": "Task", "project": project_id, "status": "Open", "subject": row["subject"],
                            "exp_start_date": row["start"], "exp_end_date": row["finish"], "parent_task": parent,
                            "is_group": int(row["isGroup"]), "is_milestone": int(row["isMilestone"])})
        task.insert()
        ids[str(uid)] = task.name
        expected_rows[task.name] = {"subject": row["subject"], "start": row["start"], "finish": row["finish"],
                                    "isGroup": row["isGroup"], "isMilestone": row["isMilestone"],
                                    "parentTaskId": parent, "status": "Open", "relations": []}

    if not parent_links.keys() <= expected_rows.keys():
        raise ExchangeError("native_task_changed", 422)
    # Save each group once, in outline order, using the stock controller. Saving
    # a nested group then finds its link already present in the parent group.
    for parent_id in expected_rows:
        if parent_id not in parent_links:
            continue
        parent = frappe.get_doc("Task", parent_id, for_update=True)
        if parent.project != project_id:
            raise ExchangeError("native_task_changed", 422)
        present = {entry.task for entry in parent.depends_on}
        for task_id, subject in parent_links[parent_id]:
            if task_id not in present:
                parent.append("depends_on", {"doctype": "Task Depends On", "task": task_id, "subject": subject})
                present.add(task_id)
        parent.save()

    linked = {}
    if relation:
        for link in links:
            predecessor = ids[str(link["fromUniqueId"])]
            successor = ids[str(link["toUniqueId"])]
            kind = relation["types"][RELATION_TYPES[link["type"]]]
            linked[successor] = expected_rows[successor]["relations"]
            linked[successor].append({"field": relation["field"], "predecessor": predecessor, "type": kind,
                                      "bufferDays": 0, "active": True})
        for task_id, entries in linked.items():
            task = frappe.get_doc("Task", task_id, for_update=True)
            for row in entries:
                task.append(row["field"], {"predecessor": row["predecessor"], "type": row["type"], "buffer_days": 0,
                                           "is_active": 1, "project": project_id})
            task.save()
    return ids, expected_rows


def save_revision(project_id: str, source_file: str, extraction: dict, profile: dict, worker_bindings: dict,
                  task_ids: dict[str, str], *, accept_manual_summary_projection: bool = False,
                  expected_import: dict[str, dict] | None = None) -> dict:
    store = FrappeExchangeStore()
    project = store.read_project(project_id)
    schedule = mpp_import.revision_snapshot(extraction, profile, worker_bindings, task_ids,
                                            accept_manual_summary_projection=accept_manual_summary_projection)
    with store.write_scope(project_id):
        source_revision = store.revision(project_id)
        native = _check_scope(store, project, task_ids, lock=True, expected_import=expected_import)
    return _insert_revision(project_id, source_file, source_revision, native, schedule)


def _insert_revision(project_id: str, source_file: str, source_revision: str, native: dict, schedule: dict) -> dict:
    revision_id = str(uuid4())
    schedule.update({"projectId": project_id, "revisionId": revision_id, "sourceRevision": source_revision,
                     "nativeProjection": native})
    digest = _digest(schedule)
    frappe.get_doc({"doctype": SCHEDULE_REVISION, "revision_id": revision_id, "project": project_id,
                    "source_file": source_file, "source_revision": source_revision, "schedule_hash": digest,
                    "native_fingerprint": _digest(native), "schedule_json": json.dumps(schedule, ensure_ascii=False),
                    }).insert(ignore_permissions=True)
    return {"scheduleRevisionId": revision_id, "sourceRevision": source_revision, "scheduleHash": digest}


def current_schedule_revision_id(project_id: str, source_revision: str, *, lock: bool = False) -> str | None:
    return frappe.db.get_value(SCHEDULE_REVISION, {"project": project_id, "source_revision": source_revision},
                               "name", order_by="creation desc, name desc", for_update=lock)


def latest_schedule_revision_id(project_id: str, *, lock: bool = False) -> str | None:
    return frappe.db.get_value(SCHEDULE_REVISION, {"project": project_id}, "name",
                               order_by="creation desc, name desc", for_update=lock)


def read_derivation_base(project_id: str, source_revision: str) -> tuple[dict, str] | None:
    """Read the still-current minute revision before an authorized native write."""
    revision_id = current_schedule_revision_id(project_id, source_revision, lock=True)
    if revision_id is None:
        return None
    try:
        return _read_revision(project_id, revision_id, lock=True)
    except ExchangeError:
        # Minute revisions require a readable source and full scope. Native Task writes have separate permissions.
        return None


def save_creation_revision(store: FrappeExchangeStore, project: Document, base: tuple[dict, str],
                           task_id: str, native_uid: int, source_revision: str) -> None:
    schedule, source_file = base
    prior_ids = schedule["taskIds"]
    uid = native_uid if str(native_uid) not in prior_ids else max(map(int, prior_ids)) + 1
    snapshots = (schedule["stored"], schedule["recalculated"])
    row_ids = [max(row["rowId"] for row in snapshot["positions"]) + 1 for snapshot in snapshots]
    if not all(mpp_import._positive_id(value) for value in (uid, *row_ids)) or len(prior_ids) >= mpp_import._MAX_ROWS:
        return
    task_ids = {**prior_ids, str(uid): task_id}
    native = _read_derived_projection(store, project, task_ids, schedule.get("assignmentBindings"))
    if native is None:
        return
    created = native["tasks"][str(uid)]
    existing_tasks = {key: value for key, value in native["tasks"].items() if key != str(uid)}
    if (existing_tasks != schedule["nativeProjection"]["tasks"] or created["dependsOn"] or created["relations"]
            or any(created["planning"].values())):
        return

    for snapshot, row_id in zip(snapshots, row_ids, strict=True):
        _append_unscheduled_root(snapshot, uid, row_id, created["subject"])
    schedule["taskIds"] = task_ids
    _save_derived_revision(project.name, source_file, source_revision, native, schedule)


def save_deletion_revision(store: FrappeExchangeStore, project: Document, base: tuple[dict, str],
                           task_id: str, source_revision: str) -> None:
    schedule, source_file = base
    removed_uid = next((uid for uid, mapped in schedule["taskIds"].items() if mapped == task_id), None)
    if removed_uid is None or len(schedule["taskIds"]) < 2:
        return
    stored = _without_detached_root(schedule["stored"], int(removed_uid))
    recalculated = _without_detached_root(schedule["recalculated"], int(removed_uid))
    if stored is None or recalculated is None:
        return

    task_ids = {uid: mapped for uid, mapped in schedule["taskIds"].items() if uid != removed_uid}
    native = _read_derived_projection(store, project, task_ids, schedule.get("assignmentBindings"))
    expected = {uid: row for uid, row in schedule["nativeProjection"]["tasks"].items() if uid != removed_uid}
    if native is None or native["tasks"] != expected:
        return

    schedule.update(stored=stored, recalculated=recalculated, taskIds=task_ids)
    _save_derived_revision(project.name, source_file, source_revision, native, schedule)


def _without_detached_root(snapshot: dict, uid: int) -> dict | None:
    model, tasks, positions = mpp_import._model(snapshot)
    task, position = tasks[uid], positions[uid]
    if (position["parentUniqueId"] is not None or task["summary"] or task["milestone"]
            or any(row["parentUniqueId"] == uid for row in positions.values())
            or any(uid in (row["fromUniqueId"], row["toUniqueId"]) for row in model["dependencies"])
            or any(row["taskUniqueId"] == uid for row in model["assignments"])):
        return None
    remaining = [row for row in model["tasks"] if row["uniqueId"] != uid]
    if not _known_plan_bounds_after_deletion(snapshot, task, remaining):
        return None

    # Project renumbers rows and default WBS codes after removal, while preserving custom WBS.
    removed_row = position["rowId"]
    siblings: dict[int | None, int] = defaultdict(int)
    outline = {}
    codes = {}
    renumbered = set()
    for position in sorted(positions.values(), key=lambda row: row["rowId"]):
        task_uid, parent = position["taskUniqueId"], position["parentUniqueId"]
        siblings[parent] += 1
        ordinal = str(siblings[parent])
        outline[task_uid] = ordinal if parent is None else f"{outline[parent]}.{ordinal}"
        if task_uid == uid:
            continue
        wbs = tasks[task_uid]["wbs"]
        if position["rowId"] > removed_row and wbs == outline[task_uid]:
            root, dot, remainder = wbs.partition(".")
            wbs = f"{int(root) - 1}{dot}{remainder}"
            renumbered.add(wbs)
        codes[task_uid] = wbs
    occurrences = Counter(codes.values())
    if any(occurrences[code] > 1 for code in renumbered):
        return None

    remaining_positions = [
        {**row, "rowId": row["rowId"] - int(row["rowId"] > removed_row)}
        for row in snapshot["positions"] if row["taskUniqueId"] != uid
    ]
    remaining_tasks = [
        {**row, "wbs": codes[row["uniqueId"]]} for row in remaining
    ]
    remaining_model = {**model, "tasks": remaining_tasks}
    if calendar := task["calendar"]:
        retained_calendars = {snapshot["projectCalendar"], *(row["calendar"] for row in remaining_tasks),
                              *(row["baseCalendar"] for row in model["resources"])}
        if calendar.casefold() not in {name.casefold() for name in retained_calendars if name is not None}:
            for group in ("weekdays", "exceptions"):
                remaining_model[group] = [row for row in model[group] if row["calendar"].casefold() != calendar.casefold()]
    return {**snapshot, "positions": remaining_positions, "model": remaining_model}


def _known_plan_bounds_after_deletion(snapshot: dict, task: dict, remaining: list[dict]) -> bool:
    if any(task["progress"].get(field) for field in ("actualWorkMinutes", "percentComplete", "percentWorkComplete")):
        return False
    actual_dates = task["progress"].get("actualDates")
    if actual_dates is None or any(actual_dates.values()):
        return False
    schedule = task["schedule"]
    start, finish = (mpp_import._date(schedule[key]) for key in ("start", "finish"))
    if start is None and finish is None:
        return task["manual"] and schedule["durationMinutes"] is None

    plan_start, plan_finish = (mpp_import._date(snapshot[key]) for key in ("projectStart", "projectFinish"))
    if plan_start is None or plan_finish is None or start is None or finish is None:
        return False
    if not plan_start <= start <= finish <= plan_finish:
        return False

    surviving_schedules = [row["schedule"] for row in remaining if not row["summary"]]
    return (
        (start > plan_start or any(mpp_import._date(row["start"]) == plan_start for row in surviving_schedules))
        and (finish < plan_finish or any(mpp_import._date(row["finish"]) == plan_finish for row in surviving_schedules))
    )


def save_field_revision(store: FrappeExchangeStore, project: Document, base: tuple[dict, str],
                        changes: dict[str, TaskChanges], source_revision: str) -> None:
    schedule, source_file = base
    task_ids = schedule["taskIds"]
    uid_by_task = {task_id: uid for uid, task_id in task_ids.items()}
    if not changes.keys() <= uid_by_task.keys():
        return
    native = _read_derived_projection(store, project, task_ids, schedule.get("assignmentBindings"))
    if native is None:
        return

    expected = schedule["nativeProjection"]["tasks"]
    titles = {}
    for task_id, fields in changes.items():
        uid = uid_by_task[task_id]
        if "title" in fields:
            expected[uid]["subject"] = titles[uid] = fields["title"]
        if "typeId" in fields:
            actual_type = native["tasks"][uid]["planning"]["type"]
            if (actual_type or None) != fields["typeId"]:
                return
            expected[uid]["planning"]["type"] = actual_type
    if native["tasks"] != expected:
        return

    # The business type belongs to the native projection. Project's model type controls scheduling.
    for snapshot in (schedule["stored"], schedule["recalculated"]):
        for row in snapshot["model"]["tasks"]:
            if (uid := str(row["uniqueId"])) in titles:
                row["name"] = titles[uid]
    _save_derived_revision(project.name, source_file, source_revision, native, schedule)


def _read_derived_projection(store: FrappeExchangeStore, previous: Document, task_ids: dict[str, str],
                             assignment_bindings: dict | None, *, allow_untracked_assignments: bool = False) -> dict | None:
    try:
        current = store.read_project(previous.name, for_update=True)
        if any(previous.get(field) != current.get(field) for field in _PROJECT_SCHEDULE_FIELDS):
            return None
        return _check_scope(store, current, task_ids, lock=True, assignment_bindings=assignment_bindings,
                            allow_untracked_assignments=allow_untracked_assignments)
    except ExchangeError:
        return None


def _save_derived_revision(project_id: str, source_file: str, source_revision: str, native: dict, schedule: dict) -> dict:
    previous_revision_id = schedule["revisionId"]
    schedule.pop("scheduleHash")
    schedule["derivedFromScheduleRevisionId"] = previous_revision_id
    schedule.setdefault("importScheduleRevisionId", previous_revision_id)
    return _insert_revision(project_id, source_file, source_revision, native, schedule)


def _append_unscheduled_root(snapshot: dict, uid: int, row_id: int, subject: str) -> None:
    positions = snapshot["positions"]
    tasks = snapshot["model"]["tasks"]
    wbs_codes = {task["wbs"] for task in tasks}
    outline_number = 1 + sum(row["parentUniqueId"] is None for row in positions)
    while str(outline_number) in wbs_codes:
        outline_number += 1
    positions.append({"taskUniqueId": uid, "rowId": row_id, "parentUniqueId": None})
    tasks.append({
        "uniqueId": uid, "name": subject, "wbs": str(outline_number), "outlineLevel": 1,
        "manual": True, "summary": False, "milestone": False, "type": 0, "effortDriven": False, "calendar": None,
        "schedule": dict.fromkeys(("start", "finish", "durationMinutes", "critical", "totalSlackMinutes", "freeSlackMinutes")),
        "baseline": {"start": None, "finish": None, "workMinutes": 0},
        "progress": {"workMinutes": 0, "actualWorkMinutes": 0, "percentComplete": 0, "percentWorkComplete": 0,
                     "actualDates": {"start": None, "finish": None}},
        "constraint": {"type": 0, "date": None, "deadline": None},
    })


def revision_schedule(project_id: str, revision_id: str, *, lock: bool = False, require_task_export: bool = False,
                      frozen_export: bool = False, explicit_saved_revision: bool = False) -> dict:
    """Read one frozen schedule, with current permissions for all records in that schedule."""
    schedule, _ = _read_revision(project_id, revision_id, lock=lock, require_task_export=require_task_export,
                                 frozen_export=frozen_export or explicit_saved_revision,
                                 check_saved_assignments=frozen_export or explicit_saved_revision)
    schedule.pop("workerBindings")
    schedule.pop("assignmentBindings", None)
    schedule["nativeProjection"].pop("assignments", None)
    return schedule


def _read_revision(project_id: str, revision_id: str, *, lock: bool, require_task_export: bool = False,
                   frozen_export: bool = False, allow_untracked_assignments: bool = False,
                   check_saved_assignments: bool = False) -> tuple[dict, str]:
    store = FrappeExchangeStore()
    project = store.read_project(project_id)
    record, schedule = _load_schedule_record(project.name, revision_id, lock=lock and not frozen_export)
    with store.write_scope(project_id) if lock else nullcontext():
        if not frozen_export and store.revision(project_id) != record.source_revision:
            raise ExchangeError("schedule_projection_changed", 409)
        if lock and not frozen_export:
            project = store.read_project(project_id, for_update=True)
        native = _check_scope(store, project, schedule["taskIds"], lock=lock, require_task_export=require_task_export,
                              frozen_export=frozen_export, assignment_bindings=schedule.get("assignmentBindings"),
                              allow_untracked_assignments=(allow_untracked_assignments
                                                           or schedule.get("allowUntrackedAssignments") is True))
        if not frozen_export and _digest(native) != record.native_fingerprint:
            raise ExchangeError("schedule_projection_changed", 409)
        if check_saved_assignments:
            _check_saved_assignment_access(schedule["taskIds"], schedule.get("assignmentBindings", {}), lock=lock)
    _require_source_access(project, record.source_file, schedule["sourceSha256"], lock=lock)
    bindings = schedule["workerBindings"]
    if any(binding["kind"] == "worker" and not worker_access(binding["workerId"]) for binding in bindings.values()):
        raise ExchangeError("schedule_worker_forbidden", 403)
    return {**schedule, "scheduleHash": record.schedule_hash}, record.source_file


def _load_schedule_record(project_id: str, revision_id: str, *, lock: bool) -> tuple[dict, dict]:
    record = frappe.db.get_value(SCHEDULE_REVISION, {"name": _uuid(revision_id), "project": project_id},
                                 ["source_file", "source_revision", "schedule_hash", "native_fingerprint", "schedule_json"],
                                 as_dict=True, for_update=lock)
    if not record:
        raise ExchangeError("schedule_revision_not_found", 404)
    try:
        schedule = json.loads(record.schedule_json)
        if (not hmac.compare_digest(_digest(schedule), record.schedule_hash) or schedule["schemaVersion"] != 1
                or schedule["revisionId"] != revision_id or schedule["projectId"] != project_id
                or schedule["sourceRevision"] != record.source_revision
                or _digest(schedule["nativeProjection"]) != record.native_fingerprint):
            raise ExchangeError("schedule_revision_corrupt", 409)
    except (ValueError, TypeError, KeyError, UnicodeError, RecursionError) as error:
        raise ExchangeError("schedule_revision_corrupt", 409) from error
    return record, schedule


def _require_source_access(project, source_file: str, digest: str, *, lock: bool) -> None:
    try:
        source = frappe.get_doc("File", source_file, for_update=lock)
        if (not source.is_private or source.attached_to_doctype != "Project" or source.attached_to_name != project.name
                or not source.has_permission("read")):
            raise ExchangeError("schedule_source_forbidden", 403)
        content = source.get_content()
        if not isinstance(content, bytes) or sha256(content).hexdigest() != digest:
            raise ExchangeError("schedule_source_changed", 409)
    except (frappe.DoesNotExistError, frappe.PermissionError, OSError) as error:
        frappe.clear_last_message()
        raise ExchangeError("schedule_source_forbidden", 403) from error
