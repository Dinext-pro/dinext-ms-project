"""Store a native assignment, its minute revision and its retry receipt together."""

import hashlib
import hmac
import json
from collections import defaultdict
from typing import TypedDict

import frappe
from frappe.model import get_permitted_fields
from frappe.model.document import Document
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
_RESOLUTION_FIELDS = {"scheduleRevisionId", "assignmentId", "expectedVersion", "keepCurrent"}
_DOCTYPE = frappe_schedule.WORKLOAD_ASSIGNMENT


class AssignmentConflictPreview(TypedDict):
    batchId: str
    taskId: str
    taskUid: int
    resourceUid: int
    originalScheduleRevisionId: str
    currentScheduleRevisionId: str
    currentRevision: str
    originalWorkMinutes: None
    localWorkMinutes: int
    currentAssignment: exchange.SavedAssignment | None
    canUseCurrent: bool
    canUseLocal: bool


@frappe.whitelist(methods=["GET"])
def assignment_options(project_id: str, plan_id: str, task_id: str, profile_id: str) -> dict:
    """Offer bound resources with a real project role covering the unchanged task period."""
    try:
        exchange._identifier(task_id, "invalid_task_id")
        store = _bound_store(project_id, plan_id)
        _writable_project(store, project_id, {"planId": plan_id}, lock=False)
        policy = profile_service.resolve(project_id, "managed-plan", profile_id)
        _require_assignment_profile(policy)
        options, = _assignment_options(project_id, store.revision(project_id), policy["profileHash"], task_id)
        return options
    except exchange.ExchangeError as error:
        return _error(error)
    except (frappe.PermissionError, frappe.DoesNotExistError):
        frappe.clear_messages()
        return _error(exchange.ExchangeError("native_write_forbidden", 403))


def assignment_snapshot_options(project_id: str, revision: str, profile_hash: str) -> list[dict] | None:
    """The optional assignment grant must not make a title snapshot unavailable."""
    try:
        return _assignment_options(project_id, revision, profile_hash)
    except (exchange.ExchangeError, frappe.PermissionError, frappe.DoesNotExistError):
        frappe.clear_messages()
        return None


def _assignment_options(project_id: str, revision: str, profile_hash: str, task_id: str | None = None) -> list[dict]:
    _require_assignment_app()
    from project_workload_assignment.pwa_dates.validation import _covers, load_team_capacity_rows

    schedule_id = frappe_schedule.current_schedule_revision_id(project_id, revision)
    if schedule_id is None:
        raise exchange.ExchangeError("stale_schedule_revision", 409)
    schedule, _ = frappe_schedule._read_revision(
        project_id, schedule_id, lock=False, allow_untracked_assignments=True,
    )
    stored, stored_tasks, stored_positions = mpp_import._model(schedule["stored"])
    recalculated, recalculated_tasks, recalculated_positions = mpp_import._model(schedule["recalculated"])
    eligible = []
    for uid, name in schedule["taskIds"].items():
        if task_id is not None and task_id != name:
            continue
        uid = int(uid)
        try:
            start, finish = _task_period(stored_tasks[uid])
            if (start, finish) != _task_period(recalculated_tasks[uid]):
                raise exchange.ExchangeError("assignment_period_unverified", 422)
            # Check the same Work rollup as the write operation before showing the editor.
            _planned_work_updates(stored_tasks, stored_positions, uid, 1)
            _planned_work_updates(recalculated_tasks, recalculated_positions, uid, 1)
        except exchange.ExchangeError:
            if task_id is not None:
                raise
            continue
        eligible.append((uid, name, start, finish))
    if not eligible:
        if task_id is not None:
            raise exchange.ExchangeError("assignment_task_mismatch", 409)
        return []

    occupied = defaultdict(set)
    for model in (stored, recalculated):
        for row in model["assignments"]:
            occupied[row["taskUniqueId"]].add(row["resourceUniqueId"])
    recalculated_resources = {row["uniqueId"] for row in recalculated["resources"]}
    bindings = schedule["workerBindings"]
    resources = []
    for resource in stored["resources"]:
        uid = resource["uniqueId"]
        binding = bindings.get(str(uid))
        if uid in recalculated_resources and binding and binding["kind"] == "worker":
            worker = frappe.db.get_value("Worker", binding["workerId"], ["name", "wuser"], as_dict=True)
            if worker and worker.wuser:
                token = _resource_binding(schedule["projectId"], worker.name, worker.wuser)
                resources.append((uid, resource["name"], worker.wuser, token))
    team = defaultdict(lambda: defaultdict(list))
    first = min(start.date() for _, _, start, _ in eligible)
    last = max(finish.date() for _, _, _, finish in eligible)
    for row in load_team_capacity_rows(project_id, first, last):
        if not row.get("virtual_worker") and row.get("pt_participant") and row.get("pt_role"):
            team[row["pt_participant"]][row["pt_role"]].append(row)
    result = []
    for uid, name, start, finish in eligible:
        intent = {"taskId": name, "start": start.isoformat(), "finish": finish.isoformat(),
                  "assignment": {"workMinutes": 1}}
        choices = []
        for resource_uid, resource_name, user, token in resources:
            if resource_uid in occupied[uid]:
                continue
            for role, rows in team.get(user, {}).items():
                if _covers(rows, start.date(), finish.date()):
                    try:
                        _draft_assignment({**intent, "roleId": role}, user)
                    except exchange.ExchangeError as error:
                        if task_id is not None or error.code != "native_write_forbidden":
                            raise
                        continue
                    choices.append({"resourceUid": resource_uid, "resourceName": resource_name, "roleId": role,
                                    "resourceBinding": token})
        choices.sort(key=lambda choice: (choice["resourceName"], choice["roleId"], choice["resourceUid"]))
        result.append({"taskId": name, "taskUid": uid, "start": intent["start"], "finish": intent["finish"],
                       "scheduleRevisionId": schedule_id, "baseRevision": revision, "profileHash": profile_hash,
                       "choices": choices})
    return result


@frappe.whitelist(methods=["POST"])
def assignment_conflict(project_id: str, command: str) -> AssignmentConflictPreview | dict[str, str]:
    """Compare an authorized frozen addition with a saved assignment for the same pair."""
    try:
        intent, _ = _read_command(command)
        _require_assignment_app()
        store = _bound_store(project_id, intent["planId"])
        project = store.read_project(project_id)
        revision = store.revision(project.name)
        current_id = frappe_schedule.current_schedule_revision_id(project.name, revision)
        if current_id is None:
            raise exchange.ExchangeError("stale_schedule_revision", 409)
        base, _ = frappe_schedule._read_revision(
            project.name, intent["scheduleRevisionId"], lock=False, frozen_export=True,
        )
        current, _ = frappe_schedule._read_revision(project.name, current_id, lock=False, allow_untracked_assignments=True)
        native = intent["assignment"]
        task_uid, resource_uid = native["taskUniqueId"], native["resourceUniqueId"]
        if base["sourceRevision"] != intent["baseRevision"] or base["taskIds"].get(str(task_uid)) != intent["taskId"]:
            raise exchange.ExchangeError("assignment_task_mismatch", 409)
        if _native_assignment(base, task_uid, resource_uid) is not None:
            raise exchange.ExchangeError("assignment_already_present", 409)

        competing = _native_assignment(current, task_uid, resource_uid)
        saved = current.get("assignmentBindings", {}).get(str(competing["uniqueId"])) if competing else None
        document = _assignment_conflict_record(current, intent, saved) if saved else None
        apply_current = apply_local = False
        if (saved and competing is not None and document is not None and project.has_permission("write")
                and _only_assignment_added(base, current, competing, saved)):
            apply_current, apply_local = _assignment_conflict_permissions(project.name, intent, document, saved)
        return {
            "batchId": intent["batchId"], "taskId": intent["taskId"], "taskUid": task_uid, "resourceUid": resource_uid,
            "originalScheduleRevisionId": intent["scheduleRevisionId"], "currentScheduleRevisionId": current_id,
            "currentRevision": revision, "originalWorkMinutes": None, "localWorkMinutes": native["workMinutes"],
            "currentAssignment": saved if document is not None else None,
            "canUseCurrent": apply_current, "canUseLocal": apply_local,
        }
    except exchange.ExchangeError as error:
        return _error(error)
    except (frappe.PermissionError, frappe.DoesNotExistError):
        frappe.clear_messages()
        return _error(exchange.ExchangeError("assignment_not_accessible", 403))


def _native_assignment(schedule: dict, task_uid: int, resource_uid: int) -> dict | None:
    rows = schedule["stored"]["model"]["assignments"]
    matches = [row for row in rows if row["taskUniqueId"] == task_uid and row["resourceUniqueId"] == resource_uid]
    if len(matches) > 1:
        raise exchange.ExchangeError("assignment_schedule_unsupported", 422)
    return matches[0] if matches else None


def _only_assignment_added(base: dict, current: dict, native: dict, saved: exchange.SavedAssignment) -> bool:
    if base["revisionId"] == current["revisionId"] or base["nativeProjection"]["tasks"] != current["nativeProjection"]["tasks"]:
        return False
    if saved["workMinutes"] != native["workMinutes"] or native["actualWorkMinutes"]:
        return False
    try:
        _append_to_plan(base, {"assignment": native, "start": saved["start"], "finish": saved["finish"]})
    except exchange.ExchangeError:
        return False
    bindings = {**base.get("assignmentBindings", {}), str(native["uniqueId"]): saved}
    stable = ("projectId", "sourceSha256", "taskIds", "workerBindings", "profile", "manualSummaryProjection", "stored", "recalculated")
    return bindings == current.get("assignmentBindings") and all(base.get(key) == current.get(key) for key in stable)


def _assignment_conflict_record(schedule: dict, intent: dict, saved: exchange.SavedAssignment) -> Document | None:
    try:
        user = _assigned_user(schedule, intent, lock=False)
    except (exchange.ExchangeError, frappe.PermissionError, frappe.DoesNotExistError):
        frappe.clear_messages()
        return None
    document = frappe.get_doc(_DOCTYPE, saved["assignmentId"])
    if (document.user == user and document.task == intent["taskId"] and str(document.modified) == saved["version"]):
        return document
    return None


def _assignment_conflict_permissions(project_id: str, intent: dict, document: Document,
                                     saved: exchange.SavedAssignment) -> tuple[bool, bool]:
    from project_workload_assignment.project_workload_assignment.project_workload.core.types import WORKLOAD_FIXED_HOURS

    try:
        _require_assignment_profile(profile_service.resolve(project_id, "managed-plan", intent["profileId"]))
    except exchange.ExchangeError:
        return False, False
    writable = set(get_permitted_fields(_DOCTYPE, permission_type="write"))
    same_period = saved["start"] == intent["start"] and saved["finish"] == intent["finish"]
    return True, bool(
        same_period and document.role == intent["roleId"] and document.workload == WORKLOAD_FIXED_HOURS
        and not document.task_dates and "wl_value" in writable and document.has_permission("write")
    )


@frappe.whitelist(methods=["POST"])
def apply_assignment(project_id: str, command: str) -> exchange.Receipt | dict[str, str | bool]:
    """Apply one approved addition or a versioned decision about an existing assignment."""
    writing = False
    receipt_checked = False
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
            receipt_checked = True
            _require_assignment_app()
            if policy_error is not None:
                raise policy_error
            assert policy is not None
            _require_assignment_profile(policy)
            if store.previously_applied(project_id, [op_id]):
                raise exchange.ExchangeError("operation_already_applied", 409)
            if revision != intent["baseRevision"]:
                raise exchange.ExchangeError("stale_revision", 409)
            project = _writable_project(store, project_id, intent, lock=True)
            resolution = intent.get("resolution")
            expected_schedule = resolution["scheduleRevisionId"] if resolution else intent["scheduleRevisionId"]
            current_id = frappe_schedule.current_schedule_revision_id(project_id, revision, lock=True)
            if current_id != expected_schedule:
                raise exchange.ExchangeError("stale_schedule_revision", 409)
            schedule, source_file = frappe_schedule._read_revision(
                project_id, current_id, lock=True, allow_untracked_assignments=True,
            )
            user = _assigned_user(schedule, intent)
            if resolution:
                assignment, saved = _prepare_assignment_resolution(project.name, schedule, intent, user)
                if not resolution["keepCurrent"]:
                    writing = True
                    assignment.wl_value = intent["assignment"]["workMinutes"] / 60
                    assignment.save(ignore_permissions=False)
                    saved = _saved_assignment(assignment.name, intent, user, assignment.workload)
                    current_id = _archive_assignment(store, project, schedule, source_file, revision, saved)
            else:
                _append_to_plan(schedule, intent)
                assignment = _draft_assignment(intent, user)
                workload = assignment.workload
                writing = True
                assignment.insert(ignore_permissions=False)
                saved = _saved_assignment(assignment.name, intent, user, workload)
                current_id = _archive_assignment(store, project, schedule, source_file, revision, saved)
            receipt: exchange.Receipt = {
                "batchId": batch_id, "revision": revision, "applied": 1, "requestSha256": request_digest,
                "assignment": saved, "scheduleRevisionId": current_id,
            }
            writing = True
            store.save_receipt(project_id, batch_id, fingerprint, receipt, [op_id])
            return receipt
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))
    except (exchange.ExchangeError, frappe.PermissionError, frappe.ValidationError,
            frappe.DoesNotExistError, frappe.DuplicateEntryError) as error:
        if writing:
            frappe.db.rollback()
        if not isinstance(error, exchange.ExchangeError):
            frappe.clear_messages()
            error = (exchange.ExchangeError("native_write_forbidden", 403) if isinstance(error, frappe.PermissionError)
                     else exchange.ExchangeError("native_write_rejected", 422))
        response: dict[str, str | bool] = dict(_error(error))
        if receipt_checked and 400 <= error.status < 500:
            response["rejectedWithoutWrite"] = True
        return response


def _archive_assignment(store, project, schedule: dict, source_file: str, revision: str,
                        saved: exchange.SavedAssignment) -> str:
    bindings = schedule.setdefault("assignmentBindings", {})
    bindings[str(saved["assignmentUid"])] = saved
    projection = frappe_schedule._read_derived_projection(
        store, project, schedule["taskIds"], bindings, allow_untracked_assignments=True,
    )
    if (projection is None or projection["tasks"] != schedule["nativeProjection"]["tasks"]
            or store.revision(project.name) != revision):
        raise exchange.ExchangeError("schedule_projection_changed", 409)
    return frappe_schedule._save_derived_revision(project.name, source_file, revision, projection, schedule)["scheduleRevisionId"]


def _prepare_assignment_resolution(project_id: str, schedule: dict, intent: dict, user: str):
    from project_workload_assignment.project_workload_assignment.project_workload.core.types import WORKLOAD_FIXED_HOURS

    resolution, native = intent["resolution"], intent["assignment"]
    base, _ = frappe_schedule._read_revision(project_id, intent["scheduleRevisionId"], lock=False, frozen_export=True)
    existing = _native_assignment(schedule, native["taskUniqueId"], native["resourceUniqueId"])
    saved = schedule.get("assignmentBindings", {}).get(str(native["uniqueId"]))
    if (not existing or not saved or saved["assignmentId"] != resolution["assignmentId"]
            or saved["version"] != resolution["expectedVersion"]
            or existing["uniqueId"] != native["uniqueId"]
            or saved["start"] != intent["start"] or saved["finish"] != intent["finish"]
            or not _only_assignment_added(base, schedule, existing, saved)):
        raise exchange.ExchangeError("assignment_conflict_changed", 409)
    document = frappe.get_doc(_DOCTYPE, saved["assignmentId"], for_update=True)
    if str(document.modified) != saved["version"] or document.task != intent["taskId"] or document.user != user:
        raise exchange.ExchangeError("assignment_conflict_changed", 409)
    if resolution["keepCurrent"]:
        if native != existing:
            raise exchange.ExchangeError("assignment_conflict_changed", 409)
        return document, saved

    if not document.has_permission("write") or "wl_value" not in get_permitted_fields(_DOCTYPE, permission_type="write"):
        raise exchange.ExchangeError("native_write_forbidden", 403)
    if document.role != intent["roleId"] or document.workload != WORKLOAD_FIXED_HOURS or document.task_dates:
        raise exchange.ExchangeError("assignment_conflict_changed", 409)
    delta = native["workMinutes"] - existing["workMinutes"]
    for phase in ("stored", "recalculated"):
        model, tasks, positions = mpp_import._model(schedule[phase])
        for progress, work in _planned_work_updates(tasks, positions, native["taskUniqueId"], delta):
            progress["workMinutes"] = work
        index = model["assignments"].index(existing)
        model["assignments"][index] = native
    return document, saved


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
    if (not isinstance(intent, dict) or set(intent) - {"resourceBinding", "resolution"} != _COMMAND_FIELDS
            or type(intent["schemaVersion"]) is not int or intent["schemaVersion"] != 1
            or type(intent["profileVersion"]) is not int or intent["profileVersion"] < 1
            or ("resourceBinding" in intent and not _is_digest(intent["resourceBinding"]))
            or not all(_is_digest(intent[key]) for key in ("profileHash", "baseRevision"))):
        raise exchange.ExchangeError("invalid_assignment_command", 422)
    for key in ("planId", "batchId", "opId", "scheduleRevisionId"):
        exchange._uuid(intent[key])
    if "resolution" in intent:
        resolution = intent["resolution"]
        if (not isinstance(resolution, dict) or set(resolution) != _RESOLUTION_FIELDS
                or type(resolution["keepCurrent"]) is not bool or "resourceBinding" not in intent):
            raise exchange.ExchangeError("invalid_assignment_command", 422)
        exchange._uuid(resolution["scheduleRevisionId"])
        exchange._identifier(resolution["assignmentId"], "invalid_assignment_id")
        exchange._identifier(resolution["expectedVersion"], "invalid_assignment_version")
        if resolution["scheduleRevisionId"] == intent["scheduleRevisionId"]:
            raise exchange.ExchangeError("invalid_assignment_command", 422)
    profile_service._validate_id(intent["profileId"])
    exchange._identifier(intent["taskId"], "invalid_task_id")
    exchange._identifier(intent["roleId"], "invalid_assignment_role")
    if intent["siteId"] != frappe.local.site or intent["userId"] != frappe.session.user:
        raise exchange.ExchangeError("forbidden", 403)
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


def _assigned_user(schedule: dict, intent: dict, *, lock: bool = True) -> str:
    native = intent["assignment"]
    if schedule["taskIds"].get(str(native["taskUniqueId"])) != intent["taskId"]:
        raise exchange.ExchangeError("assignment_task_mismatch", 409)
    binding = schedule["workerBindings"].get(str(native["resourceUniqueId"]))
    if not binding or binding["kind"] != "worker":
        raise exchange.ExchangeError("assignment_worker_unbound", 409)
    worker = frappe.get_doc("Worker", binding["workerId"], for_update=lock)
    worker.check_permission("read")
    if not worker.wuser:
        raise exchange.ExchangeError("assignment_worker_unbound", 409)
    if "resourceBinding" in intent and not hmac.compare_digest(
        intent["resourceBinding"], _resource_binding(schedule["projectId"], worker.name, worker.wuser),
    ):
        raise exchange.ExchangeError("assignment_worker_changed", 409)
    return worker.wuser


def _resource_binding(project_id: str, worker_id: str, user_id: str) -> str:
    return exchange._digest(["assignment-recipient", project_id, worker_id, user_id])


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
            or start.second or start.microsecond or finish.second or finish.microsecond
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
        if (work is None or work < 0 or not 0 <= work + minutes <= 2**31 - 1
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
