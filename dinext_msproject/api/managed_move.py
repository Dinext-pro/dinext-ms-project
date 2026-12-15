"""Preview and apply a task move in the current verified Project schedule."""

import hashlib
import hmac
import json
from copy import deepcopy
from dataclasses import dataclass
from time import time

import frappe
from frappe.model.document import Document

from dinext_msproject import exchange, frappe_schedule, mpp_import, mpp_move, profile_service
from dinext_msproject.api.managed import _bound_store, _is_digest, _unique_fields, _validate_document_rules
from dinext_msproject.api.managed_structure import _PREVIEW_SECONDS, _sign_structure, _structural_policy, _writable_project
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_store import check_project_rollup_source

_INTENT_FIELDS = {
    "schemaVersion", "batchId", "siteId", "userId", "planId", "profileId", "profileVersion", "profileHash",
    "baseRevision", "scheduleRevisionId", "taskId", "parentTaskId", "beforeTaskId",
}
_COMMAND_FIELDS = {"intent", "previewToken", "validUntil", "summaryChanges"}
_SUMMARY_FIELDS = {"taskId", "percentComplete", *mpp_import._SCHEDULE}
_SUMMARY_PROGRESS_FIELDS = {
    "taskId", "workMinutes", "actualWorkMinutes", "percentWorkComplete", "actualStart", "actualFinish", "milestone",
}
_ORDER_FIELD = "custom_tree_order"
_MAX_COMMAND_LENGTH = 2 * 1024 * 1024


@dataclass
class MoveContext:
    project: Document
    schedule: dict
    source_file: str
    move: mpp_move.Move
    order: dict[int, int | None]


def task_move_schedule_revision(project_id: str, revision: str) -> str | None:
    revision_id = frappe_schedule.current_schedule_revision_id(project_id, revision)
    if revision_id is not None:
        try:
            frappe_schedule._read_revision(project_id, revision_id, lock=False)
        except exchange.ExchangeError:
            return None
    return revision_id


@frappe.whitelist(methods=["POST"])
def preview_task_move(project_id: str, intent: dict) -> dict:
    """Check the move and sign its starting state without writing a task."""
    try:
        store = _open_intent(project_id, intent)
        policy = _move_policy(project_id, intent, lock=False)
        context = _context(store, project_id, intent, policy, lock=False)
        _require_matching_tree_order(context)
        if store.revision(project_id) != intent["baseRevision"]:
            raise exchange.ExchangeError("stale_revision", 409)
        ids = context.schedule["taskIds"]
        tasks = {row["uniqueId"]: row for row in context.schedule["recalculated"]["model"]["tasks"]}
        valid_until = int(time()) + _PREVIEW_SECONDS
        return {
            "validUntil": valid_until,
            "previewToken": _sign(project_id, intent, context, policy, valid_until),
            "summaryTaskIds": [ids[str(uid)] for uid in sorted(context.move.summaries)],
            "positions": [
                {"taskId": ids[str(uid)], "parentTaskId": ids.get(str(position.parent)),
                 "rowId": position.row, "outlineLevel": position.level,
                 "wbs": position.outline if tasks[uid]["wbs"] == context.move.before[uid].outline else tasks[uid]["wbs"]}
                for uid, position in context.move.after.items()
            ],
        }
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def apply_task_move(project_id: str, command: str) -> dict:
    """Apply a confirmed move and save the minute revision and receipt together."""
    writing = False
    try:
        request, digest = _read_command(command)
        intent = request["intent"]
        store = _open_intent(project_id, intent)
        batch_id = intent["batchId"]
        fingerprint = exchange._digest(["moveTask", digest])
        if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
            return previous
        observed_project = store.read_project(project_id)
        try:
            policy = _move_policy(project_id, intent, lock=True)
            policy_error = None
        except exchange.ExchangeError as error:
            policy = None
            policy_error = error

        with store.write_scope(project_id):
            if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
                return previous
            if policy_error is not None:
                raise policy_error
            assert policy is not None
            if request["validUntil"] <= int(time()):
                raise exchange.ExchangeError("preview_expired", 409)
            if store.previously_applied(project_id, [batch_id]):
                raise exchange.ExchangeError("operation_already_applied", 409)
            context = _context(store, project_id, intent, policy, lock=True)
            check_project_rollup_source(observed_project, context.project)
            if not hmac.compare_digest(request["previewToken"], _sign(
                project_id, intent, context, policy, request["validUntil"]
            )):
                raise exchange.ExchangeError("preview_changed", 409)

            try:
                projected = mpp_move.apply(context.schedule, context.move, request["summaryChanges"],
                                           request["summaryProgress"])
            except exchange.ExchangeError as error:
                raise exchange.ExchangeError("move_schedule_unverified", 422) from error
            expected, dates = _native_updates(context, projected, intent)
            for task_id, values in dates.items():
                store._read_editable_task(project_id, task_id, values, for_update=True)
            task = store._read_editable_task(project_id, intent["taskId"], _parent_field(context), for_update=True)
            writing = True
            for task_id, values in dates.items():
                frappe.db.set_value("Task", task_id, values)
            _remove_legacy_parent_link(store, context, task)
            # ERPNext updates the nested-set tree and parent-generated dependencies.
            task.parent_task = intent["parentTaskId"]
            task.flags.ignore_reschedule = True
            task.save()
            _write_order(context)
            schedule = context.schedule
            native = frappe_schedule._read_derived_projection(
                store, context.project, schedule["taskIds"], schedule.get("assignmentBindings")
            )
            if native is None or native["tasks"] != expected or (
                native.get("assignments") != schedule["nativeProjection"].get("assignments")
            ):
                raise exchange.ExchangeError("move_native_projection_changed", 409)
            revision = store.revision(project_id)
            saved = frappe_schedule._save_derived_revision(project_id, context.source_file, revision, native, schedule)
            response = {
                "batchId": batch_id, "applied": 1, "revision": revision, "requestSha256": digest,
                "scheduleRevisionId": saved["scheduleRevisionId"],
            }
            store.save_receipt(project_id, batch_id, fingerprint, response, [batch_id])
            return response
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
        code, status = ("native_write_forbidden", 403) if isinstance(error, frappe.PermissionError) else (
            "native_write_rejected", 422
        )
        return _error(exchange.ExchangeError(code, status))


def _read_command(command: str) -> tuple[dict, str]:
    invalid = exchange.ExchangeError("invalid_task_move_command", 422)
    if not isinstance(command, str) or len(command) > _MAX_COMMAND_LENGTH:
        raise invalid
    try:
        request = json.loads(command, object_pairs_hook=_unique_fields)
        digest = hashlib.sha256(command.encode("utf-8")).hexdigest()
    except (ValueError, RecursionError) as error:
        raise invalid from error
    if (not isinstance(request, dict) or request.keys() not in (_COMMAND_FIELDS, _COMMAND_FIELDS | {"summaryProgress"})
            or not _is_digest(request["previewToken"]) or type(request["validUntil"]) is not int
            or request["validUntil"] <= 0):
        raise invalid
    changes = request["summaryChanges"]
    if not isinstance(changes, list) or len(changes) > mpp_import._MAX_ROWS:
        raise invalid
    by_task = {}
    for row in changes:
        if not isinstance(row, dict) or row.keys() != _SUMMARY_FIELDS:
            raise invalid
        task_id = exchange._identifier(row["taskId"], "invalid_task_id")
        percent = row["percentComplete"]
        if task_id in by_task or (percent is not None and (type(percent) is not int or not 0 <= percent <= 100)):
            raise invalid
        by_task[task_id] = row
    request["summaryChanges"] = by_task
    progress = request.get("summaryProgress", [])
    if not isinstance(progress, list) or len(progress) > mpp_import._MAX_ROWS:
        raise invalid
    by_task = {}
    for row in progress:
        if not isinstance(row, dict) or row.keys() != _SUMMARY_PROGRESS_FIELDS:
            raise invalid
        task_id = exchange._identifier(row["taskId"], "invalid_task_id")
        work, actual, percent = (row[key] for key in ("workMinutes", "actualWorkMinutes", "percentWorkComplete"))
        if (task_id in by_task or not all(type(value) is int for value in (work, actual, percent))
                or not 0 <= actual <= work <= 2147483647 or not 0 <= percent <= 100
                or type(row["milestone"]) is not bool):
            raise invalid
        try:
            start, finish = (mpp_import._date(row[key]) for key in ("actualStart", "actualFinish"))
        except exchange.ExchangeError as error:
            raise invalid from error
        if finish is not None and (start is None or finish < start):
            raise invalid
        by_task[task_id] = row
    request["summaryProgress"] = by_task
    return request, digest


def _open_intent(project_id: str, intent: dict):
    if (not isinstance(intent, dict) or intent.keys() != _INTENT_FIELDS
            or type(intent["schemaVersion"]) is not int or intent["schemaVersion"] != 1
            or type(intent["profileVersion"]) is not int or intent["profileVersion"] < 1
            or not all(_is_digest(intent[key]) for key in ("profileHash", "baseRevision"))):
        raise exchange.ExchangeError("invalid_task_move_intent", 422)
    for key in ("planId", "batchId", "scheduleRevisionId"):
        exchange._uuid(intent[key])
    profile_service._validate_id(intent["profileId"])
    exchange._identifier(intent["taskId"], "invalid_task_id")
    for field in ("parentTaskId", "beforeTaskId"):
        if intent[field] is not None:
            exchange._identifier(intent[field], "invalid_task_id")
    if (intent["siteId"], intent["userId"]) != (frappe.local.site, frappe.session.user):
        raise exchange.ExchangeError("journal_identity_mismatch", 403)
    return _bound_store(project_id, intent["planId"])


def _move_policy(project_id: str, intent: dict, *, lock: bool) -> dict:
    profile = _structural_policy(project_id, intent, lock=lock)
    if profile["profile"].get("allowTaskMove") is not True:
        raise exchange.ExchangeError("task_move_disabled", 403)
    return profile


def _context(store, project_id: str, intent: dict, policy: dict, *, lock: bool) -> MoveContext:
    revision = store.revision(project_id)
    if revision != intent["baseRevision"]:
        raise exchange.ExchangeError("stale_revision", 409)
    project = _writable_project(store, project_id, intent, lock=lock)
    schedule_id = frappe_schedule.current_schedule_revision_id(project_id, revision, lock=lock)
    if schedule_id != intent["scheduleRevisionId"]:
        raise exchange.ExchangeError("stale_schedule_revision", 409)
    schedule, source_file = frappe_schedule._read_revision(project_id, schedule_id, lock=lock)
    move = mpp_move.prepare(schedule, intent["taskId"], intent["parentTaskId"], intent["beforeTaskId"])
    context = MoveContext(project, schedule, source_file, move, {})
    ids = schedule["taskIds"]
    task = store._read_editable_task(project_id, intent["taskId"], _parent_field(context), for_update=lock)
    _validate_document_rules(policy, [(task, {"parent_task": intent["parentTaskId"]})])
    if move.previous_parent != move.parent:
        # Reparenting may update both parents through native Task hooks.
        for uid in sorted({move.previous_parent, move.parent} - {None}):
            store._read_editable_task(project_id, ids[str(uid)], (), for_update=lock)
    if frappe.get_meta("Task").has_field(_ORDER_FIELD):
        for uid in sorted({uid for siblings in move.siblings for uid in siblings}):
            sibling = store._read_editable_task(project_id, ids[str(uid)], (), for_update=lock)
            context.order[uid] = sibling.get(_ORDER_FIELD)
    return context


def _parent_field(context: MoveContext) -> tuple[str, ...]:
    return ("parent_task",) if context.move.previous_parent != context.move.parent else ()


def _sign(project_id: str, intent: dict, context: MoveContext, policy: dict, valid_until: int) -> str:
    return _sign_structure("move", project_id, intent, context.order, policy, valid_until)


def _require_matching_tree_order(context: MoveContext) -> None:
    # Equal ranks are valid for rows without an explicit order in older imports.
    previous = {}
    for uid, position in context.move.before.items():
        if uid not in context.order:
            continue
        rank = context.order[uid] or 0
        if rank < previous.get(position.parent, 0):
            raise exchange.ExchangeError("stale_tree_order", 409)
        previous[position.parent] = rank


def _native_updates(context: MoveContext, projected: dict, intent: dict) -> tuple[dict, dict]:
    ids, move = context.schedule["taskIds"], context.move
    expected = deepcopy(context.schedule["nativeProjection"]["tasks"])
    expected[str(move.task)]["parentTaskId"] = intent["parentTaskId"]
    if move.previous_parent != move.parent:
        if move.previous_parent is not None:
            old = expected[str(move.previous_parent)]
            old["dependsOn"] = [task for task in old["dependsOn"] if task != intent["taskId"]]
        if move.parent is not None:
            links = expected[str(move.parent)]["dependsOn"]
            if intent["taskId"] not in links:
                links.append(intent["taskId"])
    dates = {}
    for uid in sorted(move.summaries):
        row = expected[str(uid)]
        updates = {}
        for key, field in (("start", "exp_start_date"), ("finish", "exp_end_date")):
            if row[key] != projected[uid][key]:
                row[key] = updates[field] = projected[uid][key]
        if updates:
            dates[ids[str(uid)]] = updates
    return expected, dates


def _write_order(context: MoveContext) -> None:
    ids = context.schedule["taskIds"]
    for siblings in context.move.siblings:
        for index, uid in enumerate(siblings, 1):
            if uid in context.order and context.order[uid] != index * 10:
                frappe.db.set_value("Task", ids[str(uid)], _ORDER_FIELD, index * 10)


def _remove_legacy_parent_link(store, context: MoveContext, task: Document) -> None:
    move = context.move
    if (move.previous_parent is None or move.previous_parent == move.parent
            or hasattr(task, "remove_from_previous_parent_depends_on")):
        return

    # Older Task controllers add the new parent's link without removing the old one.
    previous_id = context.schedule["taskIds"][str(move.previous_parent)]
    parent = store._read_editable_task(context.project.name, previous_id, ("depends_on",), for_update=True)
    remaining = [entry for entry in parent.depends_on if entry.task != task.name]
    if len(remaining) != len(parent.depends_on):
        parent.set("depends_on", remaining)
        parent.flags.ignore_reschedule = True
        parent.save()
