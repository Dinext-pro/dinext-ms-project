"""Preview and apply changes from an MPP issued for this Dinext project."""

import hmac
from copy import deepcopy
from dataclasses import dataclass
from hashlib import sha256

import frappe

from dinext_msproject import frappe_schedule, mpp_import, mpp_return_basis, mpp_source, new_project_import, profile_service
from dinext_msproject.api import mpp
from dinext_msproject.exchange import ExchangeError, _digest
from dinext_msproject.frappe_store import FrappeExchangeStore

_TASK_FIELDS = {"subject": "subject", "start": "exp_start_date", "finish": "exp_end_date",
                "parentUid": "parent_task", "isGroup": "is_group", "isMilestone": "is_milestone"}
_MODEL_FIELDS = ("dependencies", "resources", "assignments", "weekdays", "exceptions", "statusDate")
_PLANNING_FIELDS = ("start", "finish", "parentTaskId", "isGroup", "isMilestone", "relations", "planning", "dependsOn")
_ACTUAL_FIELDS = ("actualDates", "actualWorkMinutes")
_PERCENT_FIELDS = ("percentComplete", "percentWorkComplete")


@dataclass
class ReturnPlan:
    report: dict
    tasks: dict[int, dict]
    current: dict
    task_ids: dict[str, str]
    extraction: dict
    profile: dict
    workers: dict
    assignments: dict
    relations: list[tuple[dict | None, dict | None]]
    update_order: bool
    manual_summary: bool


def writable_project(store: FrappeExchangeStore, project_id: str, *, lock: bool = False):
    project = store.read_project(project_id, for_update=lock)
    if not mpp_return_basis.accepts_return(project):
        raise ExchangeError("forbidden", 403)
    return project


def has_tasks(project_id: str) -> bool:
    return bool(frappe.db.exists("Task", {"project": project_id}))


def preview(project_id: str, extraction: dict, *, accept_manual_summary: bool = False,
            accept_additional_baselines: bool = False) -> dict:
    store = FrappeExchangeStore()
    project = writable_project(store, project_id)
    if extraction.get("status") in mpp_import._REJECTED:
        report, _ = mpp_import.review(extraction, {}, {}, compatibility_confirmed=True)
        return {**report, "projectId": project.name, "updateExisting": True, "changes": [], "canCommit": False}
    plan = _prepare(store, project, extraction, accept_manual_summary, accept_additional_baselines, lock=False)
    return plan.report


def confirm(project_id: str, source_name: str, source: bytes, inspect, request_id: str, preview_token: str,
            *, accept_manual_summary: bool = False, accept_additional_baselines: bool = False) -> dict:
    store = FrappeExchangeStore(plan_id="mpp-file-return")
    if not isinstance(preview_token, str):
        raise ExchangeError("preview_changed", 409)
    fingerprint = _digest([preview_token, sha256(source).hexdigest(), source_name,
                           accept_manual_summary, accept_additional_baselines])
    with store.write_scope(project_id):
        # A current read and the same Project lock protect both replay and the Task writes.
        store.revision(project_id)
        project = writable_project(store, project_id, lock=True)
        if existing := store.find_receipt(project_id, request_id):
            if not hmac.compare_digest(existing[0], fingerprint):
                raise ExchangeError("request_id_reused", 409)
            if not set(existing[1]["taskIds"].values()) <= {task.task_id for task in store.visible_tasks(project_id)}:
                raise ExchangeError("forbidden", 403)
            return existing[1]
        plan = _prepare(store, project, inspect(), accept_manual_summary, accept_additional_baselines, lock=True)
        token = plan.report.get("previewToken")
        if not plan.report["canCommit"] or not token or not hmac.compare_digest(token, preview_token):
            raise ExchangeError("preview_changed", 409)
        try:
            with new_project_import.suppress_mail():
                result = _apply(store, project, plan, source_name, source)
            store.save_receipt(project_id, request_id, fingerprint, result, [])
        except Exception:
            # Staged files and Task callbacks participate in the transaction rollback.
            frappe.db.rollback()
            raise
        return result


def _issue(code, *, uid=None, field=None, base=None, source=None, current=None):
    result = mpp_import._issue(code, "task" if uid is not None else "project", uid, field=field,
                               source=source, expected=current)
    if base is not None:
        result["base"] = base
    return result


def _prepare(store, project, extraction, manual_summary, additional_baselines, *, lock):
    if type(manual_summary) is not bool or type(additional_baselines) is not bool:
        raise ExchangeError("invalid_mpp_extraction", 422)
    reference = extraction.get("returnReference")
    basis = mpp_return_basis.read(project, reference, lock=lock)
    task_ids = basis["taskIds"]
    ids = set(task_ids.values())
    revision = store.revision(project.name)
    # Hidden or removed rows cannot be interpreted as a deletion in either direction.
    available = {task.task_id for task in store.visible_tasks(project.name)}
    if available != ids or frappe.db.count("Task", {"project": project.name}) != len(ids):
        raise ExchangeError("mpp_return_task_set_changed", 409)
    current = frappe_schedule._check_scope(store, project, task_ids, lock=lock, require_task_export=True,
                                          assignment_bindings=basis["assignmentBindings"],
                                          allow_untracked_assignments=True)
    profile = profile_service.resolve(project.name, "initial-import", None, lock=lock)
    report = {"status": "changes", "projectId": project.name, "updateExisting": True, "changes": [],
              "tasks": [], "issues": [], "canCommit": False, "previewToken": None}
    # Read the same format, native phases, calendar and minute validation used by the initial importer.
    workers = {str(row["uniqueId"]): basis["workerBindings"].get(str(row["uniqueId"]), {"kind": "external"})
               for row in (extraction.get("recalculated") or {}).get("model", {}).get("resources", [])
               if row["name"]}
    imported, tasks = mpp_import.review(
        extraction, profile, workers, compatibility_confirmed=True, worker_access=frappe_schedule.worker_access,
        schedule_projection=True, accept_additional_baseline_loss=additional_baselines,
        accept_manual_summary_projection=manual_summary or basis["manualSummary"])
    report["issues"].extend(imported["issues"])
    report["tasks"] = imported.get("tasks", [])
    if not tasks or any(row["severity"] == "block" for row in report["issues"]):
        return ReturnPlan(report, {}, current, task_ids, extraction, profile, workers, {}, [], False, False)

    report["issues"].extend(mpp._projection_issues(project, tasks))
    outgoing = basis["source"]
    incoming = extraction["recalculated"]
    graph, relations, update_order = _compare(outgoing, incoming, basis, current, report, tasks)
    project_fields = mpp_return_basis.project_fields(project, lock=lock)
    current_schedule = frappe_schedule.latest_schedule_revision_id(project.name, lock=lock)
    task_order = mpp_return_basis.task_order(task_ids, lock=lock)
    if report["changes"]:
        if project_fields != basis["projectFields"]:
            report["issues"].append(_issue("mpp_return_project_conflict"))
        if current_schedule != basis["scheduleRevisionId"] or task_order != basis["taskOrder"]:
            report["issues"].append(_issue("mpp_return_schedule_conflict"))
    if not frappe.has_permission("File", "create"):
        raise ExchangeError("source_attachment_permission_denied", 403)
    relation = mpp._relation_target() if relations else None

    merged = deepcopy(extraction)
    for phase in ("onOpen", "recalculated"):
        for row in merged[phase]["model"]["tasks"]:
            row["name"] = tasks[row["uniqueId"]]["subject"]
    assignments = basis["assignmentBindings"]
    before_uids = set(task_ids)
    if set(map(str, tasks)) - before_uids and not frappe.has_permission("Task", "create"):
        raise ExchangeError("task_fields_not_writable", 403)
    if report["changes"] and not any(row["severity"] == "block" for row in report["issues"]):
        checked = task_ids.values() if graph else {
            task_ids[str(row["uid"])] for row in report["changes"] if row["field"] == "name"
        }
        for task_id in checked:
            store._read_editable_task(project.name, task_id, (), for_update=lock)
    effective_summary = bool(manual_summary or basis["manualSummary"])
    fingerprint = _digest(["mpp-return", reference, extraction["sourceSha256"], revision, current, project_fields,
                           current_schedule, task_order, relation, effective_summary, additional_baselines])
    if report["changes"] and not any(row["severity"] == "block" for row in report["issues"]):
        report["canCommit"] = True
        report["previewToken"] = mpp._token(project, fingerprint, profile, {"relation": relation})
    return ReturnPlan(report, tasks, current, task_ids, merged, profile, workers, assignments,
                      relations if relation else [], update_order, effective_summary)


def _compare(outgoing, incoming, basis, current, report, projected):
    old_model, old_tasks, old_positions = mpp_import._model(outgoing)
    model, tasks, positions = mpp_import._model(incoming)
    changes, issues = report["changes"], report["issues"]
    graph = False

    def change(uid, field, before, after):
        if before != after:
            changes.append({"uid": uid, "name": tasks[uid]["name"] if uid in tasks else None,
                            "field": field, "before": before, "after": after})
            return True
        return False

    for uid in old_tasks.keys() - tasks.keys():
        issues.append(_issue("mpp_return_missing_task", uid=uid, base=old_tasks[uid]["name"]))
    for uid in tasks.keys() - old_tasks.keys():
        protected = tasks[uid]["progress"]
        if (any(protected.get(key) not in (None, 0, {"start": None, "finish": None})
                for key in (*_ACTUAL_FIELDS, *_PERCENT_FIELDS))
                or any(value not in (None, 0) for value in tasks[uid]["baseline"].values())):
            issues.append(_issue("mpp_return_protected_field", uid=uid, field="progress"))
        graph |= change(uid, "created", None, tasks[uid]["name"])

    for uid in sorted(old_tasks.keys() & tasks.keys()):
        before, after = old_tasks[uid], tasks[uid]
        live = current["tasks"][str(uid)]
        name_changed = before["name"] != after["name"]
        if name_changed and live["subject"] not in (before["name"], after["name"]):
            issues.append(_issue("mpp_return_name_conflict", uid=uid, field="name", base=before["name"],
                                 source=after["name"], current=live["subject"]))
        elif name_changed:
            change(uid, "name", live["subject"], after["name"])
        else:
            projected[uid]["subject"] = live["subject"]
        for field in ("start", "finish", "durationMinutes"):
            graph |= change(uid, field, before["schedule"][field], after["schedule"][field])
        for field in ("manual", "type", "effortDriven", "summary", "milestone", "calendar", "constraint", "wbs"):
            graph |= change(uid, field, before[field], after[field])
        graph |= change(uid, "workMinutes", before["progress"]["workMinutes"], after["progress"]["workMinutes"])
        # Project calculates both summary percentages from their children's duration and work.
        protected = _ACTUAL_FIELDS if before["summary"] and after["summary"] else (*_ACTUAL_FIELDS, *_PERCENT_FIELDS)
        if before["baseline"] != after["baseline"] or any(before["progress"].get(field) != after["progress"].get(field)
                                                          for field in protected):
            issues.append(_issue("mpp_return_protected_field", uid=uid, field="progress"))
        graph |= change(uid, "parent", old_positions[uid]["parentUniqueId"], positions[uid]["parentUniqueId"])

    order = sorted(positions, key=lambda uid: positions[uid]["rowId"])
    original_order = sorted(old_positions, key=lambda uid: old_positions[uid]["rowId"])
    update_order = order != original_order
    graph |= change(None, "order", original_order, order)
    relations = _relation_changes(old_model["dependencies"], model["dependencies"])
    for field in _MODEL_FIELDS:
        before, after = old_model[field], model[field]
        if before != after:
            # Summarize the changed group with its affected items and keep unchanged entries out of the preview.
            if isinstance(before, list):
                old_rows = {_digest(row): row for row in before}
                new_rows = {_digest(row): row for row in after}
                before = [row for key, row in old_rows.items() if key not in new_rows]
                after = [row for key, row in new_rows.items() if key not in old_rows]
            graph |= change(None, field, before, after)
    graph |= change(None, "projectCalendar", outgoing["projectCalendar"], incoming["projectCalendar"])
    graph |= change(None, "projectStart", outgoing["projectStart"], incoming["projectStart"])

    previous_assignments = {str(row["uniqueId"]): row for row in old_model["assignments"]}
    file_assignments = {str(row["uniqueId"]): row for row in model["assignments"]}
    protected_links = (uid for uid in basis["assignmentBindings"] if previous_assignments[uid] != file_assignments.get(uid))
    if any(protected_links) or _actual_assignment_work(previous_assignments) != _actual_assignment_work(file_assignments):
        issues.append(_issue("mpp_return_protected_field", field="assignments"))
    if graph or changes:
        for uid, native in current["tasks"].items():
            before = basis["nativeTasks"][uid]
            for field in _PLANNING_FIELDS:
                if before[field] != native[field]:
                    source = projected[int(uid)].get(field) if int(uid) in projected else None
                    issues.append(_issue("mpp_return_schedule_conflict", uid=int(uid), field=field,
                                         base=before[field], source=source, current=native[field]))
    return graph, relations, update_order


def _actual_assignment_work(assignments: dict) -> dict:
    return {uid: (row["taskUniqueId"], row["resourceUniqueId"], row["actualWorkMinutes"])
            for uid, row in assignments.items() if row["actualWorkMinutes"]}


def _relation_changes(before, after):
    def index(rows):
        return {(row["fromUniqueId"], row["toUniqueId"], row["type"]): row for row in rows}

    previous, incoming = index(before), index(after)
    return [(previous.get(key), incoming.get(key)) for key in sorted(previous.keys() | incoming.keys())
            if previous.get(key) != incoming.get(key)]


def _apply(store, project, plan, source_name, source):
    project_id = project.name
    ids = dict(plan.task_ids)
    order_field = "custom_tree_order"
    use_order = plan.update_order and frappe.get_meta("Task").has_field(order_field)
    # Load parents before their children and check the parent permissions before controller hooks update the outline.
    rollup = frappe.flags.get("mpp_import_rollup_project")
    frappe.flags.mpp_import_rollup_project = project_id
    try:
        for order, (uid, row) in enumerate(plan.tasks.items(), 1):
            key = str(uid)
            desired = {field: row[name] for name, field in _TASK_FIELDS.items()}
            desired["parent_task"] = ids.get(str(row["parentUid"]))
            if use_order:
                desired[order_field] = order
            if key not in ids:
                if desired["parent_task"]:
                    store._read_editable_task(project_id, desired["parent_task"], ("depends_on",), for_update=True)
                task = frappe.get_doc({"doctype": "Task", "project": project_id, "status": "Open", **desired})
                task.flags.ignore_reschedule = True
                task.insert()
                ids[key] = task.name
            else:
                task = frappe.get_doc("Task", ids[key], for_update=True)
                before = {field: (plan.current["tasks"][key].get(name) if name != "parentUid" else
                                  plan.current["tasks"][key]["parentTaskId"]) for name, field in _TASK_FIELDS.items()}
                if use_order:
                    before[order_field] = task.get(order_field)
                values = {field: value for field, value in desired.items() if value != before.get(field)}
                if values:
                    task = store._read_editable_task(project_id, task.name, tuple(values), for_update=True)
                    if "parent_task" in values:
                        for parent in {before["parent_task"], values["parent_task"]} - {None, ""}:
                            store._read_editable_task(project_id, parent, ("depends_on",), for_update=True)
                    task.flags.ignore_reschedule = True
                    task.update(values).save()
        if plan.relations:
            _save_relations(store, project_id, ids, plan.relations)
    finally:
        frappe.flags.mpp_import_rollup_project = rollup
    frappe.get_doc("Project", project_id, for_update=True).update_project()
    native = frappe_schedule._check_scope(store, project, ids, lock=True, assignment_bindings=plan.assignments,
                                         allow_untracked_assignments=True)
    for uid, expected in plan.tasks.items():
        actual = native["tasks"][str(uid)]
        if (any(actual[name] != expected[name] for name in ("subject", "start", "finish", "isGroup", "isMilestone"))
                or actual["parentTaskId"] != ids.get(str(expected["parentUid"]))):
            raise ExchangeError("native_write_rejected", 422)
    attachment = mpp_source.stage(project_id, source_name, source)
    url = attachment.file_url
    attachment.insert()
    if attachment.file_url != url or not mpp._source_matches(attachment, project_id, plan.extraction["sourceSha256"]):
        raise ExchangeError("source_attachment_failed", 422)
    schedule = mpp_import.revision_snapshot(plan.extraction, plan.profile, plan.workers, ids,
                                            accept_manual_summary_projection=plan.manual_summary)
    if plan.assignments:
        schedule["assignmentBindings"] = plan.assignments
    schedule["allowUntrackedAssignments"] = True
    saved = frappe_schedule._insert_revision(project_id, attachment.name, store.revision(project_id), native, schedule)
    return {"status": "updated", "projectId": project_id, "taskIds": ids, "sourceFileId": attachment.name, **saved}


def _save_relations(store, project_id, ids, changes):
    definition = mpp._relation_target()
    if definition is None:
        raise ExchangeError("preview_changed", 409)
    field, types = definition["field"], definition["types"]
    by_task = {}
    for before, after in changes:
        link = after or before
        task_id = ids[str(link["toUniqueId"])]
        key = (ids[str(link["fromUniqueId"])], types[frappe_schedule.RELATION_TYPES[link["type"]]])
        by_task.setdefault(task_id, {})[key] = after is not None and after["lagMinutes"] == 0
    for task_id, planned in by_task.items():
        task = store._read_editable_task(project_id, task_id, (field,), for_update=True)
        active = {(row.predecessor, row.type): row for row in task.get(field) if row.is_active}
        changed = False
        for (predecessor, kind), keep in planned.items():
            row = active.get((predecessor, kind))
            if row and not keep:
                task.remove(row)
                changed = True
            elif row and row.buffer_days:
                row.buffer_days = 0
                changed = True
            elif keep and not row:
                task.append(field, {"predecessor": predecessor, "type": kind, "buffer_days": 0,
                                    "is_active": 1, "project": project_id})
                changed = True
        if changed:
            task.flags.ignore_reschedule = True
            task.save()
