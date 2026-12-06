"""Preview and confirm one new root task in an existing managed plan."""

import hashlib
import hmac
import json
from time import time

import frappe
from frappe.model import get_permitted_fields
from frappe.model.document import Document

from dinext_msproject import exchange, profile_service
from dinext_msproject.api.managed import (
    _bound_store,
    _is_digest,
    _unique_fields,
    _validate_document_rules,
    _validate_title_policy,
)
from dinext_msproject.api.managed_structure import (
    _PREVIEW_SECONDS,
    _check_project_rollup_source,
    _sign_structure,
    _structural_policy,
    _writable_project,
)
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_schedule import read_creation_base, save_creation_revision
from dinext_msproject.frappe_store import FrappeExchangeStore

_INTENT_FIELDS = {
    "batchId", "planId", "profileId", "profileVersion", "profileHash", "baseRevision", "clientTaskId", "taskUid", "title",
    "siteId", "userId",
}


@frappe.whitelist(methods=["POST"])
def preview_task_creation(project_id: str, intent: dict) -> dict:
    """Validate the permitted title and native permissions without creating a Task."""
    try:
        store = _open_intent(project_id, intent)
        profile = _creation_policy(project_id, intent, lock=False)
        project = _writable_project(store, project_id, intent, lock=False)
        _draft_task(project, intent, profile)
        if store.revision(project_id) != intent["baseRevision"]:
            raise exchange.ExchangeError("stale_revision", 409)
        valid_until = int(time()) + _PREVIEW_SECONDS
        return {"validUntil": valid_until, "previewToken": _sign(project_id, intent, profile, valid_until)}
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def apply_task_creation(project_id: str, command: str) -> dict:
    """Bind the new native UID to the generated Task and store the receipt atomically."""
    writing = False
    try:
        command, request_digest = _read_command(command)
        intent, valid_until, preview_token = command["intent"], command["validUntil"], command["previewToken"]
        store = _open_intent(project_id, intent)
        batch_id = intent["batchId"]
        operation_ids = [batch_id, intent["clientTaskId"]]
        fingerprint = exchange._digest(["createTask", request_digest])
        if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
            return previous
        observed_project = store.read_project(project_id)
        try:
            profile = _creation_policy(project_id, intent, lock=True)
            policy_error = None
        except exchange.ExchangeError as error:
            profile = None
            policy_error = error

        with store.write_scope(project_id):
            revision = store.revision(project_id)
            if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
                return previous
            if valid_until <= int(time()):
                raise exchange.ExchangeError("preview_expired", 409)
            if policy_error is not None:
                raise policy_error
            assert profile is not None
            if store.previously_applied(project_id, operation_ids):
                raise exchange.ExchangeError("operation_already_applied", 409)
            if revision != intent["baseRevision"]:
                raise exchange.ExchangeError("stale_revision", 409)
            if not hmac.compare_digest(preview_token, _sign(project_id, intent, profile, valid_until)):
                raise exchange.ExchangeError("preview_changed", 409)
            project = _writable_project(store, project_id, intent, lock=True)
            _check_project_rollup_source(observed_project, project)
            task = _draft_task(project, intent, profile)
            schedule_base = read_creation_base(project_id, revision)

            writing = True
            task.insert(ignore_permissions=False)
            task = frappe.get_doc("Task", task.name, for_update=True)
            if (task.project != project_id or task.subject != intent["title"] or task.status != "Open"
                    or task.parent_task or task.is_group or task.is_milestone or task.type
                    or not task.creation or not task.modified):
                raise exchange.ExchangeError("native_write_rejected", 422)
            if not task.has_permission("read"):
                raise exchange.ExchangeError("native_write_forbidden", 403)
            _validate_document_rules(profile, [(task, {})])
            new_revision = store.revision(project_id)
            if schedule_base is not None:
                save_creation_revision(store, project_id, schedule_base, task.name, intent["taskUid"], new_revision)
            response: exchange.Receipt = {
                "batchId": batch_id, "applied": 1, "revision": new_revision,
                "requestSha256": request_digest,
                "createdTask": {
                    "taskId": task.name, "creation": str(task.creation), "version": str(task.modified),
                    "clientTaskId": intent["clientTaskId"], "taskUid": intent["taskUid"],
                },
            }
            store.save_receipt(project_id, batch_id, fingerprint, response, operation_ids)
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


def _read_command(frozen: str) -> tuple[dict, str]:
    try:
        command = json.loads(frozen, object_pairs_hook=_unique_fields)
        request_digest = hashlib.sha256(frozen.encode("utf-8")).hexdigest()
    except (ValueError, TypeError, RecursionError) as error:
        raise exchange.ExchangeError("invalid_creation_command", 422) from error
    if (
        not isinstance(command, dict) or set(command) != {"intent", "validUntil", "previewToken"}
        or not _is_digest(command["previewToken"]) or type(command["validUntil"]) is not int
        or command["validUntil"] <= 0
    ):
        raise exchange.ExchangeError("invalid_creation_command", 422)
    return command, request_digest


def _open_intent(project_id: str, intent: dict) -> FrappeExchangeStore:
    if (
        not isinstance(intent, dict) or set(intent) != _INTENT_FIELDS
        or type(intent["profileVersion"]) is not int or intent["profileVersion"] < 1
        or not all(_is_digest(intent[field]) for field in ("profileHash", "baseRevision"))
        or type(intent["taskUid"]) is not int or not 0 < intent["taskUid"] <= 2**31 - 1
        or intent["batchId"] == intent["clientTaskId"]
    ):
        raise exchange.ExchangeError("invalid_creation_intent", 422)
    for key in ("batchId", "planId", "clientTaskId"):
        exchange._uuid(intent[key])
    if intent["siteId"] != frappe.local.site or intent["userId"] != frappe.session.user:
        raise exchange.ExchangeError("forbidden", 403)
    profile_service._validate_id(intent["profileId"])
    exchange._identifier(intent["title"], "invalid_title")
    return _bound_store(project_id, intent["planId"])


def _creation_policy(project_id: str, intent: dict, *, lock: bool) -> profile_service.EffectiveProfileResponse:
    profile = _structural_policy(project_id, intent, lock=lock)
    if profile["profile"].get("allowTaskCreation") is not True:
        raise exchange.ExchangeError("task_creation_disabled", 403)
    _validate_title_policy(profile)
    return profile


def _draft_task(project: Document, intent: dict, profile: profile_service.EffectiveProfileResponse) -> Document:
    task = frappe.new_doc("Task")
    task.update({"project": project.name, "subject": intent["title"], "status": "Open", "is_group": 0, "is_milestone": 0})
    if not task.has_permission("create") or "subject" not in get_permitted_fields("Task", permission_type="write"):
        raise exchange.ExchangeError("task_creation_forbidden", 403)
    _validate_document_rules(profile, [(task, {})])
    return task


def _sign(project_id: str, intent: dict, profile: profile_service.EffectiveProfileResponse, valid_until: int) -> str:
    return _sign_structure("create", project_id, intent, None, profile, valid_until)
