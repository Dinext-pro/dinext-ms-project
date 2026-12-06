"""Store a native assignment, its minute revision and its retry receipt together."""

import hashlib
import json
from collections import defaultdict

import frappe
from frappe.model import get_permitted_fields
from frappe.utils import getdate

from dinext_msproject import exchange, frappe_schedule, mpp_import, profile_service
from dinext_msproject.api.managed import _bound_store, _is_digest, _unique_fields
from dinext_msproject.api.managed_structure import _structural_policy, _writable_project
from dinext_msproject.api.v1 import _error

_COMMAND_FIELDS = {
    "schemaVersion", "batchId", "opId", "siteId", "userId", "planId",
    "profileId", "profileVersion", "profileHash", "baseRevision", "scheduleRevisionId",
    "taskId", "roleId", "start", "finish", "assignment",
}
_ASSIGNMENT_FIELDS = {"uniqueId", "taskUniqueId", "resourceUniqueId", "units", "workMinutes", "actualWorkMinutes"}
_DOCTYPE = frappe_schedule.WORKLOAD_ASSIGNMENT


@frappe.whitelist(methods=["GET"])
def assignment_options(project_id: str, plan_id: str, task_id: str, profile_id: str) -> dict:
    """Offer bound resources with a real project role covering the unchanged task period."""
    try:
        _require_assignment_app()
        exchange._identifier(task_id, "invalid_task_id")
        store = _bound_store(project_id, plan_id)
        _writable_project(store, project_id, {"planId": plan_id}, lock=False)
        policy = profile_service.resolve(project_id, "managed-plan", profile_id)
        _require_assignment_profile(policy)
        revision = store.revision(project_id)
        schedule_id = frappe_schedule.current_schedule_revision_id(project_id, revision)
        if schedule_id is None:
            raise exchange.ExchangeError("stale_schedule_revision", 409)
        schedule, _ = frappe_schedule._read_revision(
            project_id, schedule_id, lock=False, allow_untracked_assignments=True,
        )
        task_uid = next((int(uid) for uid, name in schedule["taskIds"].items() if name == task_id), None)
        if task_uid is None:
            raise exchange.ExchangeError("assignment_task_mismatch", 409)
        stored, stored_tasks, stored_positions = mpp_import._model(schedule["stored"])
        recalculated, recalculated_tasks, recalculated_positions = mpp_import._model(schedule["recalculated"])
        start, finish = _task_period(stored_tasks[task_uid])
        if (start, finish) != _task_period(recalculated_tasks[task_uid]):
            raise exchange.ExchangeError("assignment_period_unverified", 422)
        # Check the same Work rollup as the write operation before showing the editor.
        _planned_work_updates(stored_tasks, stored_positions, task_uid, 1)
        _planned_work_updates(recalculated_tasks, recalculated_positions, task_uid, 1)
        occupied = {row["resourceUniqueId"] for model in (stored, recalculated)
                    for row in model["assignments"] if row["taskUniqueId"] == task_uid}
        recalculated_resources = {row["uniqueId"] for row in recalculated["resources"]}
        resources = [row for row in stored["resources"]
                     if row["uniqueId"] in recalculated_resources and row["uniqueId"] not in occupied]
        intent = {"taskId": task_id, "start": start.isoformat(), "finish": finish.isoformat(),
                  "assignment": {"workMinutes": 1}}
        return {"taskId": task_id, "taskUid": task_uid, "start": intent["start"], "finish": intent["finish"],
                "scheduleRevisionId": schedule_id, "baseRevision": revision, "profileHash": policy["profileHash"],
                "choices": _choices(project_id, schedule["workerBindings"], resources, intent, start.date(), finish.date())}
    except exchange.ExchangeError as error:
        return _error(error)
    except (frappe.PermissionError, frappe.DoesNotExistError):
        frappe.clear_messages()
        return _error(exchange.ExchangeError("native_write_forbidden", 403))


def _choices(project_id, bindings, resources, intent, start, finish) -> list[dict]:
    from project_workload_assignment.pwa_dates.validation import _covers, load_team_capacity_rows

    team = defaultdict(lambda: defaultdict(list))
    for row in load_team_capacity_rows(project_id, start, finish):
        if not row.get("virtual_worker") and row.get("pt_participant") and row.get("pt_role"):
            team[row["pt_participant"]][row["pt_role"]].append(row)
    choices = []
    for resource in resources:
        binding = bindings.get(str(resource["uniqueId"]))
        if not binding or binding["kind"] != "worker":
            continue
        user = frappe.db.get_value("Worker", binding["workerId"], "wuser")
        for role, rows in team.get(user, {}).items():
            if _covers(rows, start, finish):
                _draft_assignment({**intent, "roleId": role}, user)
                choices.append({"resourceUid": resource["uniqueId"], "resourceName": resource["name"], "roleId": role})
    return sorted(choices, key=lambda choice: (choice["resourceName"], choice["roleId"], choice["resourceUid"]))


@frappe.whitelist(methods=["POST"])
def apply_assignment(project_id: str, command: str) -> exchange.Receipt | dict[str, str]:
    """Apply one approved addition produced by the managed MPP command."""
    writing = False
    try:
        intent, request_digest = _read_command(command)
        store = _bound_store(project_id, intent["planId"])
        batch_id, op_id = intent["batchId"], intent["opId"]
        fingerprint = exchange._digest(["createAssignment", request_digest])
        if previous := _matched_assignment_receipt(store, project_id, batch_id, fingerprint):
            return previous
        try:
            policy = _structural_policy(project_id, intent, lock=True)
            policy_error = None
        except exchange.ExchangeError as error:
            policy = None
            policy_error = error

        with store.write_scope(project_id):
            revision = store.revision(project_id)
            if previous := _matched_assignment_receipt(store, project_id, batch_id, fingerprint):
                return previous
            if policy_error is not None:
                raise policy_error
            assert policy is not None
            _require_assignment_profile(policy)
            if store.previously_applied(project_id, [op_id]):
                raise exchange.ExchangeError("operation_already_applied", 409)
            if revision != intent["baseRevision"]:
                raise exchange.ExchangeError("stale_revision", 409)
            project = _writable_project(store, project_id, intent, lock=True)
            current_id = frappe_schedule.current_schedule_revision_id(project_id, revision, lock=True)
            if current_id != intent["scheduleRevisionId"]:
                raise exchange.ExchangeError("stale_schedule_revision", 409)
            schedule, source_file = frappe_schedule._read_revision(
                project_id, current_id, lock=True, allow_untracked_assignments=True,
            )
            native = intent["assignment"]
            uid = str(native["uniqueId"])
            user = _assigned_user(schedule, intent)
            _append_to_plan(schedule, intent)
            assignment = _draft_assignment(intent, user)
            workload = assignment.workload

            writing = True
            assignment.insert(ignore_permissions=False)
            saved = _saved_assignment(assignment.name, intent, user, workload)
            bindings = schedule.setdefault("assignmentBindings", {})
            bindings[uid] = saved
            projection = frappe_schedule._read_derived_projection(
                store, project, schedule["taskIds"], bindings, allow_untracked_assignments=True,
            )
            if projection is None or projection["tasks"] != schedule["nativeProjection"]["tasks"]:
                raise exchange.ExchangeError("schedule_projection_changed", 409)
            if store.revision(project_id) != revision:
                raise exchange.ExchangeError("schedule_projection_changed", 409)
            archived = frappe_schedule._save_derived_revision(project_id, source_file, revision, projection, schedule)
            receipt: exchange.Receipt = {
                "batchId": batch_id, "revision": revision, "applied": 1, "requestSha256": request_digest,
                "assignment": saved, "scheduleRevisionId": archived["scheduleRevisionId"],
            }
            store.save_receipt(project_id, batch_id, fingerprint, receipt, [op_id])
            return receipt
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))
    except (exchange.ExchangeError, frappe.PermissionError, frappe.ValidationError,
            frappe.DoesNotExistError, frappe.DuplicateEntryError) as error:
        if writing:
            frappe.db.rollback()
        if isinstance(error, exchange.ExchangeError):
            return _error(error)
        frappe.clear_messages()
        if isinstance(error, frappe.PermissionError):
            return _error(exchange.ExchangeError("native_write_forbidden", 403))
        return _error(exchange.ExchangeError("native_write_rejected", 422))


def _matched_assignment_receipt(store, project_id, batch_id, fingerprint) -> exchange.Receipt | None:
    receipt = exchange._matched_receipt(store, project_id, batch_id, fingerprint)
    if receipt is not None:
        frappe_schedule.check_assignment_read(receipt["assignment"]["assignmentId"])
    return receipt


def _require_assignment_app() -> None:
    if "project_workload_assignment" not in frappe.get_installed_apps():
        raise exchange.ExchangeError("assignment_command_unavailable", 409)


def _require_assignment_profile(policy: dict) -> None:
    if policy["profile"].get("allowAssignments") is not True:
        raise exchange.ExchangeError("assignment_command_disabled", 403)


def _read_command(command: str) -> tuple[dict, str]:
    try:
        intent = json.loads(command, object_pairs_hook=_unique_fields)
        digest = hashlib.sha256(command.encode("utf-8")).hexdigest()
    except (ValueError, TypeError, RecursionError) as error:
        raise exchange.ExchangeError("invalid_assignment_command", 422) from error
    if (not isinstance(intent, dict) or set(intent) != _COMMAND_FIELDS
            or type(intent["schemaVersion"]) is not int or intent["schemaVersion"] != 1
            or type(intent["profileVersion"]) is not int or intent["profileVersion"] < 1
            or not all(_is_digest(intent[key]) for key in ("profileHash", "baseRevision"))):
        raise exchange.ExchangeError("invalid_assignment_command", 422)
    for key in ("planId", "batchId", "opId", "scheduleRevisionId"):
        exchange._uuid(intent[key])
    profile_service._validate_id(intent["profileId"])
    exchange._identifier(intent["taskId"], "invalid_task_id")
    exchange._identifier(intent["roleId"], "invalid_assignment_role")
    if intent["siteId"] != frappe.local.site or intent["userId"] != frappe.session.user:
        raise exchange.ExchangeError("forbidden", 403)
    _require_assignment_app()
    native = intent["assignment"]
    if (not isinstance(native, dict) or set(native) != _ASSIGNMENT_FIELDS
            or not all(mpp_import._positive_id(native[key]) for key in ("uniqueId", "taskUniqueId", "resourceUniqueId", "workMinutes"))
            or type(native["actualWorkMinutes"]) is not int or native["actualWorkMinutes"] != 0
            or type(native["units"]) not in (int, float) or not 0 < native["units"] <= 2**31 - 1):
        raise exchange.ExchangeError("invalid_assignment_command", 422)
    start, finish = (mpp_import._date(intent[key]) for key in ("start", "finish"))
    if (start is None or finish is None or start > finish or start.second or finish.second
            or start.microsecond or finish.microsecond):
        raise exchange.ExchangeError("invalid_assignment_period", 422)
    return intent, digest


def _assigned_user(schedule: dict, intent: dict) -> str:
    native = intent["assignment"]
    if schedule["taskIds"].get(str(native["taskUniqueId"])) != intent["taskId"]:
        raise exchange.ExchangeError("assignment_task_mismatch", 409)
    binding = schedule["workerBindings"].get(str(native["resourceUniqueId"]))
    if not binding or binding["kind"] != "worker":
        raise exchange.ExchangeError("assignment_worker_unbound", 409)
    worker = frappe.get_doc("Worker", binding["workerId"], for_update=True)
    worker.check_permission("read")
    if not worker.wuser:
        raise exchange.ExchangeError("assignment_worker_unbound", 409)
    return worker.wuser


def _append_to_plan(schedule: dict, intent: dict) -> None:
    native = intent["assignment"]
    target_uid, resource_uid = native["taskUniqueId"], native["resourceUniqueId"]
    start, finish = (mpp_import._date(intent[key]) for key in ("start", "finish"))
    for phase in ("stored", "recalculated"):
        model, tasks, positions = mpp_import._model(schedule[phase])
        if not any(row["uniqueId"] == resource_uid for row in model["resources"]):
            raise exchange.ExchangeError("assignment_schedule_unsupported", 422)
        task_start, task_finish = _task_period(tasks[target_uid])
        if not task_start <= start <= finish <= task_finish:
            raise exchange.ExchangeError("assignment_period_outside_task", 422)
        if (start, finish) != (task_start, task_finish):
            # The current MPP writer reconstructs assignment dates from its task.
            raise exchange.ExchangeError("assignment_period_unverified", 422)
        if (len(model["assignments"]) >= mpp_import._MAX_ROWS
                or any(row["uniqueId"] == native["uniqueId"] or
                       (row["taskUniqueId"], row["resourceUniqueId"]) == (target_uid, resource_uid)
                       for row in model["assignments"])):
            raise exchange.ExchangeError("assignment_already_present", 409)
        for progress, work in _planned_work_updates(tasks, positions, target_uid, native["workMinutes"]):
            progress["workMinutes"] = work
        model["assignments"].append(native)
        model["assignments"].sort(key=lambda row: row["uniqueId"])


def _task_period(task: dict):
    start, finish = (mpp_import._date(task["schedule"][key]) for key in ("start", "finish"))
    if (task["summary"] or task["milestone"] or start is None or finish is None or start >= finish
            or not (task["schedule"]["durationMinutes"] or 0) > 0):
        raise exchange.ExchangeError("assignment_schedule_unsupported", 422)
    return start, finish


def _planned_work_updates(tasks: dict, positions: dict, uid: int, minutes: int) -> list:
    visited = set()
    updates = []
    while uid is not None:
        if uid in visited or uid not in tasks:
            raise exchange.ExchangeError("assignment_schedule_unsupported", 422)
        visited.add(uid)
        progress = tasks[uid]["progress"]
        work = progress["workMinutes"]
        if (work is None or work < 0 or work + minutes > 2**31 - 1
                or progress["actualWorkMinutes"] not in (None, 0) or progress["percentWorkComplete"] not in (None, 0)):
            raise exchange.ExchangeError("assignment_schedule_unsupported", 422)
        updates.append((progress, work + minutes))
        uid = positions[uid]["parentUniqueId"]
    return updates


def _draft_assignment(intent: dict, user: str):
    from project_workload_assignment.project_workload_assignment.project_workload.core.types import WORKLOAD_FIXED_HOURS

    fields = {"task": intent["taskId"], "user": user, "role": intent["roleId"],
              "date_from": intent["start"][:10], "date_to": intent["finish"][:10], "task_dates": 0,
              "workload": WORKLOAD_FIXED_HOURS, "wl_value": intent["assignment"]["workMinutes"] / 60}
    document = frappe.get_doc({"doctype": _DOCTYPE, **fields})
    if not document.has_permission("create") or not fields.keys() <= set(get_permitted_fields(_DOCTYPE, permission_type="write")):
        raise exchange.ExchangeError("native_write_forbidden", 403)
    return document


def _saved_assignment(assignment_id: str, intent: dict, user: str, workload: str) -> exchange.SavedAssignment:
    document = frappe.get_doc(_DOCTYPE, assignment_id, for_update=True)
    document.check_permission("read")
    native = intent["assignment"]
    date_from, date_to = intent["start"][:10], intent["finish"][:10]
    if (document.task != intent["taskId"] or document.user != user or document.role != intent["roleId"]
            or str(getdate(document.date_from)) != date_from or str(getdate(document.date_to)) != date_to
            or document.task_dates or document.workload != workload or document.docstatus != 0
            or round(document.wl_value * 60) != native["workMinutes"]):
        raise exchange.ExchangeError("native_write_rejected", 422)
    return {"assignmentId": assignment_id, "version": str(document.modified), "assignmentUid": native["uniqueId"],
            "taskUid": native["taskUniqueId"], "resourceUid": native["resourceUniqueId"],
            "start": intent["start"], "finish": intent["finish"],
            "dateFrom": date_from, "dateTo": date_to, "workMinutes": native["workMinutes"]}
