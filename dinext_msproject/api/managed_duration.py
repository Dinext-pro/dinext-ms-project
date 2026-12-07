"""Apply the calculated result of one managed change to Task Duration."""

import hashlib
import json
from collections import defaultdict, deque
from copy import deepcopy
from datetime import datetime

import frappe
from frappe.utils import flt

from dinext_msproject import exchange, frappe_schedule, mpp_import, mpp_schedule, profile_service
from dinext_msproject.api.managed import _bound_store, _is_digest, _unique_fields
from dinext_msproject.api.managed_structure import _structural_policy, _writable_project
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_store import check_project_rollup_source

_COMMAND_FIELDS = {
    "schemaVersion", "batchId", "siteId", "userId", "planId", "profileId", "profileVersion", "profileHash",
    "baseRevision", "scheduleRevisionId", "taskId", "durationMinutes", "projectStart", "projectFinish", "changes",
}
_PLAN_FIELDS = ("start", "finish", "durationMinutes")
_TASK_FIELDS = {"start": "exp_start_date", "finish": "exp_end_date", "durationMinutes": "expected_time"}
_ROW_FIELDS = {"taskId", "percentComplete", *mpp_import._SCHEDULE}
_MAX_COMMAND_LENGTH = 2 * 1024 * 1024


def duration_snapshot_options(store, project_id: str, revision: str) -> dict | None:
    revision_id = frappe_schedule.current_schedule_revision_id(project_id, revision)
    if revision_id is None:
        return None
    try:
        schedule, _ = frappe_schedule._read_revision(project_id, revision_id, lock=False)
    except exchange.ExchangeError:
        return None
    task_ids = schedule["taskIds"]
    model = schedule["recalculated"]["model"]
    assigned = {row["taskUniqueId"] for row in model["assignments"]}
    targets = [task_ids[str(row["uniqueId"])] for row in model["tasks"]
               if _duration_target(row) and row["uniqueId"] not in assigned]
    available = store.editable_task_ids(project_id, targets, field="expected_time")
    if not available or store.revision(project_id) != revision:
        return None
    return {
        "scheduleRevisionId": revision_id,
        "editableTaskIds": available,
        "editableStartTaskIds": store.editable_task_ids(project_id, task_ids.values(), field="exp_start_date"),
        "editableFinishTaskIds": store.editable_task_ids(project_id, task_ids.values(), field="exp_end_date"),
    }


@frappe.whitelist(methods=["POST"])
def apply_duration(project_id: str, command: str) -> dict:
    """Save native dates, exact minutes and the idempotent receipt in one transaction."""
    writing = False
    try:
        intent, digest = _read_command(command)
        store = _bound_store(project_id, intent["planId"])
        batch_id = intent["batchId"]
        fingerprint = exchange._digest(["changeDuration", digest])
        if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
            return previous
        observed_project = store.read_project(project_id)
        try:
            policy = _structural_policy(project_id, intent, lock=True)
            policy_error = None
        except exchange.ExchangeError as error:
            policy_error = error
            policy = None

        with store.write_scope(project_id):
            revision = store.revision(project_id)
            if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
                return previous
            if policy_error is not None:
                raise policy_error
            if policy["profile"].get("allowDurationChanges") is not True:
                raise exchange.ExchangeError("duration_change_disabled", 403)
            if revision != intent["baseRevision"]:
                raise exchange.ExchangeError("stale_revision", 409)
            if store.previously_applied(project_id, [batch_id]):
                raise exchange.ExchangeError("operation_already_applied", 409)
            project = _writable_project(store, project_id, intent, lock=True)
            check_project_rollup_source(observed_project, project)
            schedule_id = frappe_schedule.current_schedule_revision_id(project_id, revision, lock=True)
            if schedule_id != intent["scheduleRevisionId"]:
                raise exchange.ExchangeError("stale_schedule_revision", 409)
            schedule, source_file = frappe_schedule._read_revision(project_id, schedule_id, lock=True)
            updates, required_fields, expected = _candidate(schedule, intent)
            documents = {
                uid: store._read_editable_task(project_id, schedule["taskIds"][str(uid)], fields, for_update=True)
                for uid, fields in required_fields.items()
            }
            writing = True
            for uid, values in updates.items():
                task = documents[uid]
                task.update(values)
                # Project already scheduled these links at minute resolution.
                task.flags.ignore_reschedule = True
                task.save()
            native = frappe_schedule._read_derived_projection(store, project, schedule["taskIds"],
                                                             schedule.get("assignmentBindings"))
            if native is None or native["tasks"] != expected or (
                native.get("assignments") != schedule["nativeProjection"].get("assignments")
            ):
                raise exchange.ExchangeError("duration_native_projection_changed", 409)
            new_revision = store.revision(project_id)
            saved = frappe_schedule._save_derived_revision(project_id, source_file, new_revision, native, schedule)
            response: exchange.Receipt = {
                "batchId": batch_id, "applied": 1, "revision": new_revision, "requestSha256": digest,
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
        if isinstance(error, frappe.PermissionError):
            return _error(exchange.ExchangeError("native_write_forbidden", 403))
        return _error(exchange.ExchangeError("native_write_rejected", 422))


def _read_command(command: str) -> tuple[dict, str]:
    error = exchange.ExchangeError("invalid_duration_command", 422)
    if not isinstance(command, str) or len(command) > _MAX_COMMAND_LENGTH:
        raise error
    try:
        intent = json.loads(command, object_pairs_hook=_unique_fields)
        digest = hashlib.sha256(command.encode("utf-8")).hexdigest()
    except (ValueError, RecursionError) as cause:
        raise error from cause
    if (not isinstance(intent, dict) or intent.keys() != _COMMAND_FIELDS
            or type(intent["schemaVersion"]) is not int or intent["schemaVersion"] != 1
            or type(intent["profileVersion"]) is not int or intent["profileVersion"] < 1
            or not all(_is_digest(intent[key]) for key in ("profileHash", "baseRevision"))
            or not mpp_import._positive_id(intent["durationMinutes"])):
        raise error
    for key in ("planId", "batchId", "scheduleRevisionId"):
        exchange._uuid(intent[key])
    profile_service._validate_id(intent["profileId"])
    exchange._identifier(intent["taskId"], "invalid_task_id")
    if (intent["siteId"], intent["userId"]) != (frappe.local.site, frappe.session.user):
        raise exchange.ExchangeError("journal_identity_mismatch", 403)
    changes = intent["changes"]
    if not isinstance(changes, list) or not 0 < len(changes) <= mpp_import._MAX_ROWS:
        raise error
    provided = set()
    for row in changes:
        if not isinstance(row, dict) or row.keys() != _ROW_FIELDS:
            raise error
        task_id = exchange._identifier(row["taskId"], "invalid_task_id")
        if task_id in provided:
            raise error
        provided.add(task_id)
        percent = row["percentComplete"]
        if percent is not None and (type(percent) is not int or not 0 <= percent <= 100):
            raise error
    return intent, digest


def _duration_target(task: dict) -> bool:
    return not (task["summary"] or task["milestone"]) and task["schedule"]["durationMinutes"] is not None


def _candidate(schedule: dict, intent: dict) -> tuple[dict, dict, dict]:
    snapshot = schedule["recalculated"]
    _, tasks, positions = mpp_import._model(snapshot)
    uid_by_task = {task_id: int(uid) for uid, task_id in schedule["taskIds"].items()}
    target = uid_by_task.get(intent["taskId"])
    if target not in tasks or not _duration_target(tasks[target]):
        raise exchange.ExchangeError("duration_task_ineligible", 422)
    changed = {row["taskId"]: row for row in intent["changes"]}
    if not changed.keys() <= uid_by_task.keys():
        raise exchange.ExchangeError("duration_scope_changed", 422)
    if (intent["taskId"] not in changed or changed[intent["taskId"]]["durationMinutes"] != intent["durationMinutes"]
            or tasks[target]["schedule"]["durationMinutes"] == intent["durationMinutes"]):
        raise exchange.ExchangeError("duration_change_missing", 422)

    model = snapshot["model"]
    affected = _affected_tasks(target, positions, model["dependencies"])
    assigned = {row["taskUniqueId"] for row in model["assignments"]}
    previous_finish = mpp_import._date(snapshot["projectFinish"])
    previous_latest = _latest_task_finish(tasks.values())
    required_fields = defaultdict(set)
    for task_id, row in changed.items():
        uid = uid_by_task[task_id]
        task = tasks[uid]
        fields = {field for field in _PLAN_FIELDS if row[field] != task["schedule"][field]}
        summary = task["summary"] and not task["manual"]
        percent_changed = row["percentComplete"] != task["progress"]["percentComplete"]
        if ((fields or percent_changed) and uid not in affected
                or ("durationMinutes" in fields and uid != target and not summary)
                or (percent_changed and not summary)):
            raise exchange.ExchangeError("duration_scope_changed", 422)
        if fields and uid in assigned:
            raise exchange.ExchangeError("duration_assignment_effect_unsupported", 422)
        required_fields[uid].update(_TASK_FIELDS[field] for field in fields)

    for phase in ("stored", "recalculated"):
        state = schedule[phase]
        _update_snapshot(state, intent, changed, schedule["taskIds"])
        _, rows, row_positions = mpp_import._model(state)
        projected, _, issues = mpp_schedule.projection(
            state, rows, row_positions, mpp_import._date,
            accept_manual_summary_projection=schedule.get("manualSummaryProjection") is True,
            allow_blank_manual_tasks=True,
        )
        if any(issue["severity"] == "block" for issue in issues):
            raise exchange.ExchangeError("duration_schedule_unverified", 422)
    finish = mpp_import._date(snapshot["projectFinish"])
    start = mpp_import._date(snapshot["projectStart"])
    latest_finish = _latest_task_finish(rows.values())
    retained_bound = (previous_finish is not None and finish == previous_finish
                      and previous_latest is not None and previous_latest < previous_finish
                      and latest_finish is not None and latest_finish <= previous_finish)
    if start is None or finish is None or start > finish or (latest_finish != finish and not retained_bound):
        raise exchange.ExchangeError("duration_schedule_unverified", 422)

    native_updates: dict[int, dict] = {}
    expected = deepcopy(schedule["nativeProjection"]["tasks"])
    for uid in sorted(positions, key=lambda key: positions[key]["rowId"]):
        before = expected[str(uid)]
        dates = projected[uid]
        values = {}
        for field in ("start", "finish"):
            if before[field] != dates[field]:
                before[field] = dates[field]
                values[_TASK_FIELDS[field]] = dates[field]
        if "expected_time" in required_fields.get(uid, ()):
            minutes = changed[schedule["taskIds"][str(uid)]]["durationMinutes"]
            hours = flt(minutes / 60, precision=9)
            values["expected_time"] = hours
            before["planning"]["expected_time"] = hours
        if values:
            native_updates[uid] = values
            required_fields[uid].update(values)
    return native_updates, {uid: fields for uid, fields in required_fields.items() if fields}, expected


def _affected_tasks(target: int, positions: dict[int, dict], dependencies: list[dict]) -> set[int]:
    successors = defaultdict(list)
    for link in dependencies:
        successors[link["fromUniqueId"]].append(link["toUniqueId"])
    affected = {target}
    queue = deque([target])
    while queue:
        uid = queue.popleft()
        for follower in (*successors[uid], positions[uid]["parentUniqueId"]):
            if follower is not None and follower not in affected:
                affected.add(follower)
                queue.append(follower)
    return affected


def _update_snapshot(snapshot: dict, intent: dict, changes: dict, task_ids: dict) -> None:
    if mpp_import._date(snapshot["projectStart"]) != mpp_import._date(intent["projectStart"]):
        raise exchange.ExchangeError("duration_scope_changed", 422)
    snapshot.update(projectStart=intent["projectStart"], projectFinish=intent["projectFinish"])
    for task in snapshot["model"]["tasks"]:
        if row := changes.get(task_ids[str(task["uniqueId"])]):
            task["schedule"] = {field: row[field] for field in mpp_import._SCHEDULE}
            task["progress"]["percentComplete"] = row["percentComplete"]


def _latest_task_finish(tasks) -> datetime | None:
    dates = (mpp_import._date(task["schedule"]["finish"]) for task in tasks)
    return max((value for value in dates if value is not None), default=None)
