"""Preview and confirm the supported initial import into a draft Project."""

import hmac
import json
import re
from hashlib import sha256

import frappe
from frappe.core.api.file import get_max_file_size as get_system_max_file_size
from frappe.model import get_permitted_fields
from frappe.model.workflow import get_workflow, get_workflow_name
from frappe.utils import get_datetime, getdate
from frappe.utils.file_manager import get_max_file_size

from dinext_msproject import mpp_import, mpp_source, new_project_import, profile_service
from dinext_msproject.api.v1 import _error
from dinext_msproject.exchange import ExchangeError, _digest, _uuid
from dinext_msproject.frappe_schedule import (
    RELATION_TYPES,
    insert_projected_tasks,
    save_revision,
    table_access,
    worker_access,
)
from dinext_msproject.frappe_schedule import revision_schedule as revision_schedule
from dinext_msproject.frappe_store import FrappeExchangeStore

_IMPORT = "MS Project Initial Import"
_IMPORT_RECEIPT_FIELDS = (
    "name", "owner", "creation", "project", "request_id", "fingerprint", "response_json", "review_json",
)
_TASK_FIELDS = ("subject", "project", "status")
_SCHEDULE_FIELDS = ("exp_start_date", "exp_end_date", "parent_task", "is_group", "is_milestone")
_GANTT_DATE_HOOK = "dinext_project_tasks_gantt.task_dates.handlers.before_validate_task"
_GANTT_DATE_DEFAULTS = "dinext_project_tasks_gantt.task_dates.preventive.apply_duration_date_defaults"
_GANTT_CHILD_DEFAULTS = "dinext_project_tasks_gantt.task_dates.child_inherit.inherit_child_forecast_dates"


def _authorize(project_id: str, *, lock: bool = False):
    project = FrappeExchangeStore().read_project(project_id, for_update=lock)
    if not (project.has_permission("read") and project.has_permission("write") and frappe.has_permission("Task", "create")):
        raise ExchangeError("forbidden", 403)
    return project


def _target_issue(project, *, lock: bool = False, schedule_projection: bool = False,
                  new_project: bool = False) -> str | None:
    if project.docstatus != 0 or project.status not in (None, "", "Open"):
        return "target_not_draft"
    if not new_project and get_workflow_name("Project"):
        workflow = get_workflow("Project")
        if not workflow.states or project.get(workflow.workflow_state_field) != workflow.states[0].state:
            return "target_not_draft"
    if not new_project and frappe.db.get_value("Task", {"project": project.name}, "name", for_update=lock):
        return "target_not_empty"
    writable = set(get_permitted_fields("Task", permission_type="write"))
    fields = frappe.get_meta("Task")
    required = (*_TASK_FIELDS, *_SCHEDULE_FIELDS) if schedule_projection else _TASK_FIELDS
    if any(name not in writable or not (field := fields.get_field(name)) or field.read_only for name in required):
        return "task_fields_not_writable"
    if not frappe.has_permission("File", "create"):
        return "source_attachment_permission_denied"
    return None


def _input(source_name: str, source_base64: str, extraction: dict, worker_bindings: dict | None,
           profile_id: str | None, compatibility_confirmed: bool, accept_default_dates: bool,
           schedule_projection: bool, accept_additional_baseline_loss: bool,
           accept_manual_summary_projection: bool) -> tuple[bytes, dict, str]:
    if not isinstance(extraction, dict):
        raise ExchangeError("invalid_mpp_extraction", 422)
    bindings = {} if worker_bindings is None else worker_bindings
    if not mpp_import.valid_worker_bindings(bindings):
        raise ExchangeError("invalid_worker_bindings", 422)
    if type(compatibility_confirmed) is not bool:
        raise ExchangeError("invalid_compatibility_confirmation", 422)
    if type(accept_default_dates) is not bool:
        raise ExchangeError("invalid_default_dates_confirmation", 422)
    if type(schedule_projection) is not bool:
        raise ExchangeError("invalid_schedule_projection_confirmation", 422)
    if type(accept_additional_baseline_loss) is not bool:
        raise ExchangeError("invalid_additional_baseline_confirmation", 422)
    if type(accept_manual_summary_projection) is not bool or (accept_manual_summary_projection and not schedule_projection):
        raise ExchangeError("invalid_manual_summary_confirmation", 422)
    source = mpp_import.decode_source(source_base64, source_name, extraction.get("sourceSha256"),
                                      max_bytes=min(get_max_file_size(), get_system_max_file_size()))
    request = mpp_import.request_hash(extraction, source_name, profile_id, bindings, compatibility_confirmed,
                                      accept_default_dates=accept_default_dates, schedule_projection=schedule_projection,
                                      accept_additional_baseline_loss=accept_additional_baseline_loss,
                                      accept_manual_summary_projection=accept_manual_summary_projection)
    return source, bindings, request


def _token(project, request: str, profile: dict, target_dates: dict, *, new_target: dict | None = None) -> str:
    secret = frappe.conf.get("encryption_key") or frappe.conf.get("db_password")
    if not isinstance(secret, str) or not secret:
        raise ExchangeError("import_signing_unavailable", 409)
    scope = [frappe.local.site, frappe.session.user]
    scope += [project.name, str(project.modified)] if new_target is None else ["new-project", _digest(new_target)]
    return mpp_import.preview_token(secret.encode("utf-8"), scope, request, profile, target_dates)


def _task_dates(task) -> dict[str, str | None]:
    return {key: getdate(value).isoformat() if value else None
            for key, value in (("start", task.exp_start_date), ("finish", task.exp_end_date))}


def _expected_task_dates(project_id: str | None) -> dict[str, str | None]:
    task = frappe.new_doc("Task", project=project_id, status="Open")
    hooks = frappe.get_doc_hooks().get("Task", {}).get("before_validate", [])
    if _GANTT_DATE_HOOK in hooks:
        frappe.get_attr(_GANTT_DATE_DEFAULTS)(task)
    return _task_dates(task)


def _target_dates(project_id: str | None, schedule_projection: bool) -> dict:
    return {"relation": _relation_target()} if schedule_projection else _expected_task_dates(project_id)


def _relation_target() -> dict | None:
    if not frappe.has_permission("Task", "write"):
        return None
    child_fields = ("predecessor", "type", "buffer_days", "is_active", "project")
    tables = [field for field in frappe.get_meta("Task").get_table_fields()
              if field.options == "Task Relation" and not field.read_only
              and table_access(field, "read", child_fields) and table_access(field, "write", child_fields)]
    if len(tables) != 1:
        return None
    relation = frappe.get_meta("Task Relation")
    kind = relation.get_field("type")
    buffer = relation.get_field("buffer_days")
    if not kind or kind.fieldtype != "Select" or not buffer or buffer.fieldtype != "Int":
        return None
    options = {value.split()[0]: value for value in (kind.options or "").splitlines() if value.strip()}
    if not set(RELATION_TYPES.values()) <= options.keys():
        return None
    return {"field": tables[0].fieldname, "types": options}


def _projection_issues(project, tasks: dict[int, dict]) -> list[dict]:
    readable = set(get_permitted_fields("Project", permission_type="read"))
    if not {"expected_start_date", "expected_end_date"} <= readable:
        return [mpp_import._issue("schedule_project_fields_unreadable", "project", project.name)]
    start = getdate(project.expected_start_date).isoformat() if project.expected_start_date else None
    finish = getdate(project.expected_end_date).isoformat() if project.expected_end_date else None
    issues = []
    hooks = frappe.get_doc_hooks().get("Task", {}).get("before_validate", [])
    inherit = frappe.get_attr(_GANTT_CHILD_DEFAULTS) if _GANTT_DATE_HOOK in hooks else None
    for uid, task in tasks.items():
        if task["start"] is None or task["finish"] is None:
            continue
        if (start and task["start"] < start) or (finish and task["finish"] > finish):
            issues.append(mpp_import._issue("schedule_outside_target_project", "task", uid,
                                           source={"start": task["start"], "finish": task["finish"]},
                                           expected={"start": start, "finish": finish}))
        parent = tasks.get(task["parentUid"])
        if inherit and parent and task["start"] == parent["start"] and task["finish"] == parent["finish"]:
            native_start, native_finish = inherit(parent["start"], parent["finish"], getdate())
            native_dates = {"start": native_start.isoformat(), "finish": native_finish.isoformat() if native_finish else None}
            if (native_dates["start"], native_dates["finish"]) != (task["start"], task["finish"]):
                issues.append(mpp_import._issue("native_child_forecast_changed", "task", uid, expected=native_dates))
    return issues


def _report(project, source: bytes, extraction: dict, bindings: dict, profile: dict,
            compatibility_confirmed: bool, target_issue: str | None, target_dates: dict,
            accept_default_dates: bool, schedule_projection: bool, accept_additional_baseline_loss: bool,
            accept_manual_summary_projection: bool) -> tuple[dict, dict]:
    report, tasks = mpp_import.review(extraction, profile, bindings, compatibility_confirmed=compatibility_confirmed,
                                      worker_access=worker_access, schedule_projection=schedule_projection,
                                      accept_additional_baseline_loss=accept_additional_baseline_loss,
                                      accept_manual_summary_projection=accept_manual_summary_projection)
    if not mpp_import.has_native_header(source) and report["status"] != "wrong_format":
        report["issues"].append(mpp_import._issue("wrong_format", "source"))
    if target_issue:
        report["issues"].append(mpp_import._issue(target_issue, "project", project.name))
    if schedule_projection and tasks:
        report["issues"].extend(_projection_issues(project, tasks))
        if report["nativeRelations"] and target_dates["relation"] is None:
            report["nativeRelations"] = []
            report["issues"].append(mpp_import._issue("native_relations_unavailable", "project", severity="warning"))
    when_unscheduled = not schedule_projection and bool(tasks) and not any(issue["severity"] == "block" for issue in report["issues"])
    if when_unscheduled:
        report["targetDefaultDates"] = target_dates
        if any(target_dates.values()):
            for uid in tasks:
                code = "native_task_default_dates" if accept_default_dates else "default_dates_not_confirmed"
                issue = mpp_import._issue(code, "task", uid, field="expected_dates",
                                          source={"start": None, "finish": None}, expected=target_dates)
                if accept_default_dates:
                    issue["severity"] = "warning"
                report["issues"].append(issue)
    report.update({"projectId": project.name, "sourceSha256": extraction["sourceSha256"],
                   "profile": mpp_import.profile_pin(profile), "canCommit": bool(tasks) and not any(
                       issue["severity"] == "block" for issue in report["issues"]), "previewToken": None})
    return report, tasks


def preview_import(project_id: str, source_name: str, source_base64: str, extraction: dict,
                   worker_bindings: dict | None = None, profile_id: str | None = None,
                   compatibility_confirmed: bool = False, accept_default_dates: bool = False,
                   schedule_projection: bool = False, accept_additional_baseline_loss: bool = False,
                   accept_manual_summary_projection: bool = False):
    try:
        project = _authorize(project_id)
        source, bindings, request = _input(source_name, source_base64, extraction, worker_bindings, profile_id,
                                           compatibility_confirmed, accept_default_dates, schedule_projection,
                                           accept_additional_baseline_loss, accept_manual_summary_projection)
        profile = profile_service.resolve(project.name, "initial-import", profile_id)
        target_issue = ("project_already_imported" if frappe.db.exists(_IMPORT, {"project": project.name})
                        else _target_issue(project, schedule_projection=schedule_projection))
        target_dates = _target_dates(project.name, schedule_projection)
        report, _tasks = _report(project, source, extraction, bindings, profile, compatibility_confirmed, target_issue,
                                 target_dates, accept_default_dates, schedule_projection, accept_additional_baseline_loss,
                                 accept_manual_summary_projection)
        if report["canCommit"]:
            report["previewToken"] = _token(project, request, profile, target_dates)
        return report
    except ExchangeError as error:
        return _error(error)


def _insert_tasks(project_id: str, tasks: dict[int, dict], target_dates: dict) -> dict[str, str]:
    result = {}
    for uid, fields in tasks.items():
        task = frappe.get_doc({"doctype": "Task", "project": project_id, "status": "Open", **fields}).insert()
        task.reload()
        if not task.has_permission("read"):
            raise ExchangeError("task_not_readable", 403)
        if (task.project != project_id or task.subject != fields["subject"] or task.status != "Open"
                or _task_dates(task) != target_dates or task.docstatus != 0
                or "type" in fields and (task.type or None) != fields["type"]):
            raise ExchangeError("native_task_changed", 422)
        result[str(uid)] = task.name
    return result


def _source_matches(source, project_id: str, digest: str) -> bool:
    if (not source.is_private or source.attached_to_doctype != "Project" or source.attached_to_name != project_id
            or not source.has_permission("read")):
        return False
    content = source.get_content()
    return isinstance(content, bytes) and sha256(content).hexdigest() == digest


def _write_import(project_id: str, request_id: str, fingerprint: str, report: dict, tasks: dict, target_dates: dict,
                  source_name: str, source: bytes, extraction: dict, profile: dict, bindings: dict,
                  schedule_projection: bool,
                  *, receipt_name: str | None = None, file_request_fingerprint: str | None = None) -> dict:
    if schedule_projection:
        task_ids, expected_import = insert_projected_tasks(project_id, tasks, report["nativeRelations"], target_dates["relation"])
    else:
        task_ids = _insert_tasks(project_id, tasks, target_dates)
    attachment = mpp_source.stage(project_id, source_name, source)
    staged_url = attachment.file_url
    attachment.insert()
    try:
        stored_source = frappe.get_doc("File", attachment.name)
        source_matches = (stored_source.file_url == staged_url
                          and _source_matches(stored_source, project_id, extraction["sourceSha256"]))
    except (frappe.DoesNotExistError, frappe.PermissionError, frappe.ValidationError, OSError) as error:
        frappe.clear_messages()
        raise ExchangeError("source_attachment_failed", 422) from error
    if not source_matches:
        frappe.clear_messages()
        raise ExchangeError("source_attachment_failed", 422)
    result = {"status": "draft", "requestId": request_id, "projectId": project_id, "taskIds": task_ids,
              "sourceSha256": extraction["sourceSha256"], "sourceFileId": attachment.name, "profile": report["profile"]}
    if schedule_projection:
        manual_summary_projected = any(issue["code"] == "manual_summary_finish_projected" for issue in report["issues"])
        result.update(save_revision(project_id, attachment.name, extraction, profile, bindings, task_ids,
                                    accept_manual_summary_projection=manual_summary_projected,
                                    expected_import=expected_import))
        result["projectionMode"] = "schedule_reference"
    created_tasks = frappe.get_all("Task", filters={"project": project_id, "name": ["in", list(task_ids.values())]},
                                  fields=["name", "creation"])
    task_created_at = {task.name: str(task.creation) for task in created_tasks}
    if len(task_created_at) != len(task_ids):
        raise ExchangeError("native_task_changed", 422)
    review = {**report, "projectId": project_id, "sourceName": source_name, "taskCreatedAt": task_created_at}
    if file_request_fingerprint is not None:
        review["fileRequestFingerprint"] = file_request_fingerprint
    receipt = frappe.get_doc({"doctype": _IMPORT, "project": project_id, "request_id": request_id,
                              "fingerprint": fingerprint, "response_json": json.dumps(result, ensure_ascii=False),
                              "review_json": json.dumps(review, ensure_ascii=False)})
    receipt.insert(ignore_permissions=True, set_name=receipt_name)
    if receipt.project != project_id or receipt.owner != frappe.session.user or receipt.name != (receipt_name or project_id):
        raise ExchangeError("import_receipt_mismatch", 409)
    return result


def _check_token_format(preview_token: str) -> None:
    if not isinstance(preview_token, str) or not re.fullmatch(r"[0-9a-f]{64}", preview_token):
        raise ExchangeError("invalid_preview_token", 422)


def schedule_source_warnings(project_id: str, schedule_revision_id: str, source_sha256: str) -> list[str]:
    """Read source-only fields from the matching initial import review."""
    receipt = frappe.db.get_value(_IMPORT, {"project": project_id}, ("response_json", "review_json"), as_dict=True)
    if receipt is None:
        return []
    try:
        result = json.loads(receipt.response_json)
        if result.get("scheduleRevisionId") != schedule_revision_id or result.get("sourceSha256") != source_sha256:
            return []
        issues = json.loads(receipt.review_json)["issues"]
        warning = "additional_baseline_in_source_only"
        return [warning] if any(item["code"] == warning for item in issues) else []
    except (AttributeError, KeyError, TypeError, ValueError) as error:
        raise ExchangeError("import_receipt_corrupt", 409) from error


def _import_error(error) -> dict[str, str]:
    if not isinstance(error, ExchangeError):
        frappe.clear_last_message()
        error = (ExchangeError("forbidden", 403) if isinstance(error, frappe.PermissionError)
                 else ExchangeError("native_import_validation_failed", 422))
    return _error(error)


def _read_import_receipt(project_id: str, stored) -> dict | None:
    try:
        receipt = json.loads(stored.response_json)
        task_ids = set(receipt["taskIds"].values())
        source_id = receipt["sourceFileId"]
        if (receipt["projectId"] != project_id or not isinstance(source_id, str) or not source_id
                or not task_ids or any(not isinstance(task_id, str) or not task_id for task_id in task_ids)):
            return None
        visible = {task.task_id for task in FrappeExchangeStore().visible_tasks(project_id, task_ids=task_ids)}
        if visible != task_ids:
            return None
        task_created_at = json.loads(stored.review_json).get("taskCreatedAt")
        for task_id in sorted(task_ids):
            task = frappe.get_doc("Task", task_id, for_update=True)
            if task.project != project_id or not task.has_permission("read"):
                return None
            if task_created_at is None:
                # A Task created after a legacy receipt cannot be one of its original tasks.
                if not task.creation or get_datetime(task.creation) > get_datetime(stored.creation):
                    return None
            elif task_created_at[task_id] != str(task.creation):
                return None
        source = frappe.get_doc("File", source_id, for_update=True)
        if not _source_matches(source, project_id, receipt["sourceSha256"]):
            return None
    except (AttributeError, KeyError, TypeError, ValueError, ExchangeError, OSError,
            frappe.DoesNotExistError, frappe.PermissionError, frappe.ValidationError):
        return None
    return receipt


def commit_import(project_id: str, source_name: str, source_base64: str, extraction: dict, preview_token: str,
                  request_id: str, worker_bindings: dict | None = None, profile_id: str | None = None,
                  compatibility_confirmed: bool = False, accept_default_dates: bool = False,
                  schedule_projection: bool = False, accept_additional_baseline_loss: bool = False,
                  accept_manual_summary_projection: bool = False, *, file_request_fingerprint: str | None = None):
    writing = False
    try:
        _authorize(project_id)
        source, bindings, request = _input(source_name, source_base64, extraction, worker_bindings, profile_id,
                                           compatibility_confirmed, accept_default_dates, schedule_projection,
                                           accept_additional_baseline_loss, accept_manual_summary_projection)
        request_id = _uuid(request_id)
        _check_token_format(preview_token)
        fingerprint = _digest([request, preview_token])
        project = _authorize(project_id, lock=True)
        existing = frappe.db.get_value(_IMPORT, {"project": project.name},
                                       _IMPORT_RECEIPT_FIELDS,
                                       as_dict=True, for_update=True)
        if existing:
            if existing.owner != frappe.session.user or existing.request_id != request_id:
                raise ExchangeError("project_already_imported", 409)
            if existing.fingerprint != fingerprint:
                raise ExchangeError("request_id_reused", 409)
            if not frappe.db.exists(_IMPORT, existing.name):
                raise ExchangeError("import_busy", 409)
            receipt = _read_import_receipt(project.name, existing)
            if receipt is None:
                frappe.clear_messages()
                raise ExchangeError("forbidden", 403)
            return receipt
        profile = profile_service.resolve(project.name, "initial-import", profile_id, lock=True)
        target_dates = _target_dates(project.name, schedule_projection)
        if not hmac.compare_digest(_token(project, request, profile, target_dates), preview_token):
            raise ExchangeError("preview_changed", 409)
        target_issue = _target_issue(project, lock=True, schedule_projection=schedule_projection)
        report, tasks = _report(project, source, extraction, bindings, profile, compatibility_confirmed, target_issue,
                                target_dates, accept_default_dates, schedule_projection, accept_additional_baseline_loss,
                                accept_manual_summary_projection)
        if not report["canCommit"]:
            raise ExchangeError(target_issue or "mpp_import_blocked", 409 if target_issue else 422)
        with new_project_import.suppress_mail():
            writing = True
            return _write_import(project.name, request_id, fingerprint, report, tasks, target_dates, source_name,
                                 source, extraction, profile, bindings, schedule_projection,
                                 file_request_fingerprint=file_request_fingerprint)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(ExchangeError("import_busy", 409))
    except (ExchangeError, frappe.PermissionError, frappe.ValidationError, frappe.DuplicateEntryError) as error:
        if writing:
            # A savepoint does not clear the attachment and Task callbacks.
            frappe.db.rollback()
        return _import_error(error)


def _new_target_review(project, source: bytes, extraction: dict, bindings: dict, profile_id: str | None,
                       compatibility_confirmed: bool, accept_default_dates: bool, schedule_projection: bool,
                       accept_additional_baseline_loss: bool, accept_manual_summary_projection: bool,
                       *, lock: bool = False) -> tuple[dict, dict, dict, dict, dict, str | None]:
    context, target_issue = new_project_import.context(project)
    if new_project_import.already_exists(project, lock=lock):
        target_issue = "target_exists"
    if not target_issue:
        target_issue = _target_issue(project, schedule_projection=schedule_projection, new_project=True)
    profile = profile_service.resolve_for_project_type(project.project_type or None, "initial-import", profile_id, lock=lock)
    target_dates = _target_dates(None, schedule_projection)
    report, tasks = _report(project, source, extraction, bindings, profile, compatibility_confirmed, target_issue,
                            target_dates, accept_default_dates, schedule_projection, accept_additional_baseline_loss,
                            accept_manual_summary_projection)
    report.update(projectId=None, target=context["target"])
    return report, tasks, profile, target_dates, context, target_issue


def preview_new_project_import(project_intent: dict, source_name: str, source_base64: str, extraction: dict,
                               worker_bindings: dict | None = None, profile_id: str | None = None,
                               compatibility_confirmed: bool = False, accept_default_dates: bool = False,
                               schedule_projection: bool = False, accept_additional_baseline_loss: bool = False,
                               accept_manual_summary_projection: bool = False):
    try:
        intent = new_project_import.parse_intent(project_intent)
        project = new_project_import.prepare(intent)
        source, bindings, request = _input(source_name, source_base64, extraction, worker_bindings, profile_id,
                                           compatibility_confirmed, accept_default_dates, schedule_projection,
                                           accept_additional_baseline_loss, accept_manual_summary_projection)
        report, _, profile, target_dates, context, _ = _new_target_review(
            project, source, extraction, bindings, profile_id, compatibility_confirmed, accept_default_dates,
            schedule_projection, accept_additional_baseline_loss, accept_manual_summary_projection)
        if report["canCommit"]:
            report["previewToken"] = _token(project, request, profile, target_dates,
                                             new_target={"intent": intent, "context": context})
        return report
    except (ExchangeError, frappe.PermissionError, frappe.ValidationError) as error:
        return _import_error(error)


def commit_new_project_import(project_intent: dict, source_name: str, source_base64: str, extraction: dict,
                              preview_token: str, request_id: str, worker_bindings: dict | None = None,
                              profile_id: str | None = None, compatibility_confirmed: bool = False,
                              accept_default_dates: bool = False, schedule_projection: bool = False,
                              accept_additional_baseline_loss: bool = False, accept_manual_summary_projection: bool = False):
    writing = False
    try:
        actor = frappe.session.user
        if actor == "Guest":
            raise ExchangeError("forbidden", 403)
        intent = new_project_import.parse_intent(project_intent)
        source, bindings, request = _input(source_name, source_base64, extraction, worker_bindings, profile_id,
                                           compatibility_confirmed, accept_default_dates, schedule_projection,
                                           accept_additional_baseline_loss, accept_manual_summary_projection)
        request_id = _uuid(request_id)
        _check_token_format(preview_token)
        receipt_name = _digest(["mpp-new-project-import", 1, frappe.local.site, actor, request_id])
        fingerprint = _digest([intent, request, preview_token])
        # A new target has no Project row to lock. Requests from its actor take
        # the same native lock before looking for a durable receipt.
        if not frappe.db.get_value("User", actor, "enabled", for_update=True):
            raise ExchangeError("forbidden", 403)
        existing = frappe.db.get_value(_IMPORT, receipt_name, _IMPORT_RECEIPT_FIELDS,
                                       as_dict=True, for_update=True)
        if existing:
            if existing.owner != actor:
                raise ExchangeError("forbidden", 403)
            # A locking read can see another request's commit before the
            # permission queries in this transaction can see its documents.
            if not frappe.db.exists(_IMPORT, receipt_name):
                raise ExchangeError("import_busy", 409)
            _authorize(existing.project, lock=True)
            if existing.fingerprint != fingerprint:
                raise ExchangeError("request_id_reused", 409)
            receipt = _read_import_receipt(existing.project, existing)
            if receipt is None:
                frappe.clear_messages()
                raise ExchangeError("forbidden", 403)
            return receipt

        project = new_project_import.prepare(intent)
        report, tasks, profile, target_dates, context, target_issue = _new_target_review(
            project, source, extraction, bindings, profile_id, compatibility_confirmed, accept_default_dates,
            schedule_projection, accept_additional_baseline_loss, accept_manual_summary_projection, lock=True)
        if target_issue:
            raise ExchangeError(target_issue, 409)
        expected = _token(project, request, profile, target_dates, new_target={"intent": intent, "context": context})
        if not hmac.compare_digest(expected, preview_token):
            raise ExchangeError("preview_changed", 409)
        if not report["canCommit"]:
            raise ExchangeError("mpp_import_blocked", 422)
        with new_project_import.suppress_mail():
            writing = True
            project.insert()
            project = _authorize(project.name, lock=True)
            if issue := _target_issue(project, lock=True, schedule_projection=schedule_projection):
                raise ExchangeError(issue, 409)
            actual, _ = new_project_import.context(project)
            if actual != context or _target_dates(project.name, schedule_projection) != target_dates:
                raise ExchangeError("native_project_changed", 422)
            return _write_import(project.name, request_id, fingerprint, report, tasks, target_dates,
                                 source_name, source, extraction, profile, bindings,
                                 schedule_projection, receipt_name=receipt_name)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(ExchangeError("import_busy", 409))
    except (ExchangeError, frappe.PermissionError, frappe.ValidationError, frappe.DuplicateEntryError) as error:
        if writing:
            # Native Project hooks and File attach commit/rollback callbacks to
            # the request transaction. A savepoint alone cannot roll those back.
            frappe.db.rollback()
        if isinstance(error, (frappe.DuplicateEntryError, frappe.UniqueValidationError)) and error.args[:1] == ("Project",):
            frappe.clear_last_message()
            error = ExchangeError("target_exists", 409)
        return _import_error(error)
