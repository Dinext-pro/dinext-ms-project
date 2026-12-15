"""Find the current schedule behind a rejected duration change."""

from typing import NotRequired, TypedDict

import frappe

from dinext_msproject import exchange, frappe_schedule, profile_service
from dinext_msproject.api import automatic_mpp_export, journal_oauth, mpp_export
from dinext_msproject.api.managed import _bound_store, _is_digest
from dinext_msproject.api.managed_duration import _duration_target, _read_command
from dinext_msproject.api.managed_structure import _writable_project
from dinext_msproject.api.v1 import _error
from dinext_msproject.mpp_project_2019 import require_probe

_PURPOSE = "internal-export"


class _DurationConflict(TypedDict):
    batchId: str
    taskId: str
    originalScheduleRevisionId: str
    currentScheduleRevisionId: str
    currentRevision: str
    localMinutes: int
    currentMinutes: int | None
    canUseLocal: bool


class _CurrentMpp(TypedDict):
    exportId: str
    scheduleRevisionId: str
    sourceRevision: str


class _CurrentMppStatus(TypedDict):
    state: str
    artifactSha256: NotRequired[str]


@frappe.whitelist(methods=["POST"])
def preview(project_id: str, command: str) -> _DurationConflict | dict[str, str]:
    """Compare the frozen local minutes with the current authorized schedule."""
    if "code" in (account := journal_oauth.account()):
        return account
    try:
        intent, digest = _read_command(command)
        store = _bound_store(project_id, intent["planId"])
        with store.write_scope(project_id):
            return _current_conflict(store, project_id, intent, digest)
    except exchange.ExchangeError as error:
        return _error(error)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))


@frappe.whitelist(methods=["POST"])
def prepare(project_id: str, command: str, schedule_revision_id: str, request_id: str) -> _CurrentMpp | dict[str, str]:
    """Reuse or queue an internal MPP for the edition shown in the conflict."""
    if "code" in (account := journal_oauth.account()):
        return account
    try:
        intent, digest = _read_command(command)
        store = _bound_store(project_id, intent["planId"])
        schedule_revision_id = exchange._uuid(schedule_revision_id)
        with store.write_scope(project_id):
            conflict = _current_conflict(store, project_id, intent, digest)
            if schedule_revision_id != conflict["currentScheduleRevisionId"]:
                raise exchange.ExchangeError("duration_conflict_changed", 409)
            require_probe()
            source_revision = conflict["currentRevision"]
            result = mpp_export._start_schedule_export(project_id, request_id, schedule_revision_id, source_revision, None,
                                                       protected_internal=True, automatic=True, reuse_automatic=True)
            if "code" in result:
                return result
            export_id = result["exportId"]
            automatic_mpp_export._enqueue_unfinished(export_id, _PURPOSE, wait_for_project=True)
            return {"exportId": export_id, "scheduleRevisionId": schedule_revision_id, "sourceRevision": source_revision}
    except exchange.ExchangeError as error:
        return _error(error)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))


@frappe.whitelist(methods=["GET"])
def status(
    project_id: str, plan_id: str, schedule_revision_id: str, source_revision: str, export_id: str,
) -> _CurrentMppStatus | dict[str, str]:
    """Return a digest only for the caller's verified current working MPP."""
    if "code" in (account := journal_oauth.account()):
        return account
    try:
        store = _bound_store(project_id, exchange._uuid(plan_id))
        schedule_revision_id = exchange._uuid(schedule_revision_id)
        _writable_project(store, project_id, {"planId": plan_id}, lock=False)
        if (not _is_digest(source_revision) or store.revision(project_id) != source_revision
                or frappe_schedule.current_schedule_revision_id(project_id, source_revision) != schedule_revision_id):
            raise exchange.ExchangeError("duration_conflict_changed", 409)
        job = mpp_export._verified_job(export_id, mpp_export._AUTOMATIC_VERIFIER, _PURPOSE, lock=False)
        schedule = job["schedule"]
        if (schedule is None or schedule["projectId"] != project_id or schedule["revisionId"] != schedule_revision_id
                or job["sourceRevision"] != source_revision):
            raise exchange.ExchangeError("export_not_found", 404)
        state = automatic_mpp_export._verification_state(export_id, report_busy=True)
        if state == "ready":
            live = frappe_schedule.revision_schedule(project_id, schedule_revision_id, require_task_export=True)
            if live["sourceRevision"] != source_revision or live["scheduleHash"] != schedule["scheduleHash"]:
                raise exchange.ExchangeError("duration_conflict_changed", 409)
            return {"state": state, "artifactSha256": _artifact_digest(export_id)}
        return {"state": state}
    except exchange.ExchangeError as error:
        if error.code == "schedule_projection_changed":
            error = exchange.ExchangeError("duration_conflict_changed", 409)
        return _error(error)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))


def _artifact_digest(export_id: str) -> str:
    digest = frappe.db.get_value(mpp_export._EXPORT, export_id, "artifact_sha256")
    if not _is_digest(digest):
        # Earlier verified exports may only carry the digest in the protected receipt.
        result = mpp_export._download_export(export_id, "report", _PURPOSE, enrollment=mpp_export._AUTOMATIC_VERIFIER)
        if isinstance(result, dict):
            raise exchange.ExchangeError(result["code"], frappe.response.get("http_status_code", 409))
        digest = result.json.get("artifactSha256")
        if not _is_digest(digest):
            raise exchange.ExchangeError("export_artifact_corrupt", 409)
    return digest


def _current_conflict(store, project_id: str, intent: dict, digest: str) -> _DurationConflict:
    current_revision = store.revision(project_id)
    _writable_project(store, project_id, intent, lock=True)
    fingerprint = exchange._digest(["changeDuration", digest])
    if exchange._matched_receipt(store, project_id, intent["batchId"], fingerprint) is not None:
        raise exchange.ExchangeError("duration_conflict_already_applied", 409)
    previous = frappe.db.get_value(frappe_schedule.SCHEDULE_REVISION,
                                   {"project": project_id, "name": intent["scheduleRevisionId"]}, "source_revision")
    if previous != intent["baseRevision"]:
        raise exchange.ExchangeError("duration_conflict_unavailable", 409)
    current_id = frappe_schedule.current_schedule_revision_id(project_id, current_revision, lock=True)
    if current_id is None:
        raise exchange.ExchangeError("duration_conflict_no_current_schedule", 409)
    policy = profile_service.resolve(project_id, "managed-plan", intent["profileId"])
    if (current_id == intent["scheduleRevisionId"] and current_revision == previous
            and policy["profileHash"] == intent["profileHash"]):
        raise exchange.ExchangeError("duration_conflict_unavailable", 409)

    mpp_export._require_export_permission(store.actor, _PURPOSE)
    schedule = frappe_schedule.revision_schedule(project_id, current_id, lock=True, require_task_export=True)
    model = schedule["recalculated"]["model"]
    task_id = intent["taskId"]
    task = next((row for row in model["tasks"] if schedule["taskIds"].get(str(row["uniqueId"])) == task_id), None)
    current_minutes = task["schedule"]["durationMinutes"] if task is not None else None
    can_use_local = (
        task is not None and _duration_target(task) and policy["profile"].get("allowDurationChanges") is True
        and all(row["taskUniqueId"] != task["uniqueId"] for row in model["assignments"])
        and store.editable_task_ids(project_id, [task_id], field="expected_time") == [task_id]
    )
    return {"batchId": intent["batchId"], "taskId": task_id, "originalScheduleRevisionId": intent["scheduleRevisionId"],
            "currentScheduleRevisionId": current_id, "currentRevision": current_revision,
            "localMinutes": intent["durationMinutes"], "currentMinutes": current_minutes, "canUseLocal": can_use_local}
