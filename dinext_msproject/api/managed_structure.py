"""Guard native structural changes to a bound Project with a live preview."""

import hashlib
import hmac
import json
from time import time
from typing import TypedDict

import frappe
from frappe.model.delete_doc import get_dynamic_linked_docs, get_linked_docs
from frappe.model.document import Document
from frappe.model.naming import getseries, parse_naming_series

from dinext_msproject import exchange, profile_service
from dinext_msproject.api.managed import _bound_store, _is_digest, _unique_fields
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_store import FrappeExchangeStore, find_plan_binding

_PREVIEW_SECONDS = 600
_INTENT_FIELDS = {
    "batchId", "planId", "profileId", "profileVersion", "profileHash", "baseRevision", "taskId", "expectedVersion",
}
_COMMAND_FIELDS = {"intent", "creation", "validUntil", "previewToken"}
_PROTECTED_FIELDS = (
    "parent_task", "is_group", "is_milestone", "is_template", "issue", "custom_linked_issue", "custom_parent_issue",
    "act_start_date", "act_end_date", "actual_time", "completed_on", "progress", "total_costing_amount",
    "total_billing_amount",
)


class DeletionPreview(TypedDict):
    deletion: exchange.DeletedTask
    validUntil: int
    previewToken: str


@frappe.whitelist(methods=["POST"])
def preview_task_deletion(project_id: str, intent: dict) -> DeletionPreview | dict[str, str]:
    """Check the selected task and issue a short-lived confirmation without editing it."""
    try:
        store = _open_intent(project_id, intent)
        profile = _deletion_policy(project_id, intent, lock=False)
        project = _writable_project(store, project_id, intent, lock=False)
        task = _deletable_task(project.name, intent, lock=False)
        _task_counter(task)
        deletion = _deletion_record(task)
        if store.revision(project_id) != intent["baseRevision"]:
            raise exchange.ExchangeError("stale_revision", 409)
        valid_until = int(time()) + _PREVIEW_SECONDS
        return {
            "deletion": deletion, "validUntil": valid_until,
            "previewToken": _sign(project_id, intent, deletion, profile, valid_until),
        }
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def apply_task_deletion(project_id: str, command: str):
    """Apply one confirmed native deletion and store its receipt atomically."""
    writing = False
    try:
        command, request_digest = _read_command(command)
        intent, valid_until, preview_token = command["intent"], command["validUntil"], command["previewToken"]
        store = _open_intent(project_id, intent)
        batch_id = intent["batchId"]
        fingerprint = exchange._digest(["deleteTask", request_digest])
        if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
            return previous
        # Lock in the same order as publication and managed task updates.
        observed_project = store.read_project(project_id)
        try:
            profile = _deletion_policy(project_id, intent, lock=True)
            policy_error = None
        except exchange.ExchangeError as error:
            profile = None
            policy_error = error
        with store.write_scope(project_id):
            revision = store.revision(project_id)
            if previous := exchange._matched_receipt(store, project_id, batch_id, fingerprint):
                return previous
            # Once this expires under the write lock, any same request still waiting can no longer apply.
            if valid_until <= int(time()):
                raise exchange.ExchangeError("preview_expired", 409)
            if policy_error is not None:
                raise policy_error
            assert profile is not None
            if revision != intent["baseRevision"]:
                raise exchange.ExchangeError("stale_revision", 409)
            if store.previously_applied(project_id, [batch_id]):
                raise exchange.ExchangeError("operation_already_applied", 409)
            project = _writable_project(store, project_id, intent, lock=True)
            task = _deletable_task(project.name, intent, lock=True)
            deletion = _deletion_record(task)
            series, number, width = _task_counter(task)
            if deletion["creation"] != command["creation"]:
                raise exchange.ExchangeError("stale_task", 409)
            if not hmac.compare_digest(preview_token, _sign(project_id, intent, deletion, profile, valid_until)):
                raise exchange.ExchangeError("preview_changed", 409)
            _check_project_rollup_source(observed_project, project)

            writing = True
            frappe.delete_doc("Task", deletion["taskId"], ignore_permissions=False, ignore_missing=False)
            # Native deletion queues reference cleanup by Task.name after commit.
            # Do not let the next native insert inherit that name and its cleanup.
            current = frappe.db.get_value("Series", series, "current", for_update=True, order_by="name")
            if current is None or current < number - 1:
                raise exchange.ExchangeError("task_name_series_changed", 409)
            if current == number - 1:
                getseries(series, width)
            response: exchange.Receipt = {
                "batchId": batch_id, "deletion": deletion, "applied": 1,
                "revision": store.revision(project_id), "requestSha256": request_digest,
            }
            store.save_receipt(project_id, batch_id, fingerprint, response, [batch_id])
            return response
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))
    except (exchange.ExchangeError, frappe.PermissionError, frappe.ValidationError,
            frappe.DoesNotExistError, frappe.DuplicateEntryError) as error:
        if writing:
            # A savepoint would retain native deletion callbacks on commit.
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
        digest = hashlib.sha256(frozen.encode("utf-8")).hexdigest()
    except (ValueError, TypeError, RecursionError) as error:
        raise exchange.ExchangeError("invalid_deletion_command", 422) from error
    if (
        not isinstance(command, dict) or set(command) != _COMMAND_FIELDS
        or not exchange._valid_line(command["creation"]) or not _is_digest(command["previewToken"])
        or type(command["validUntil"]) is not int or command["validUntil"] <= 0
    ):
        raise exchange.ExchangeError("invalid_deletion_command", 422)
    return command, digest


def _open_intent(project_id: str, intent: dict) -> FrappeExchangeStore:
    if (
        not isinstance(intent, dict) or set(intent) != _INTENT_FIELDS
        or type(intent["profileVersion"]) is not int or intent["profileVersion"] < 1
        or not all(_is_digest(intent[field]) for field in ("profileHash", "baseRevision"))
    ):
        raise exchange.ExchangeError("invalid_deletion_intent", 422)
    exchange._uuid(intent["batchId"])
    exchange._uuid(intent["planId"])
    profile_service._validate_id(intent["profileId"])
    exchange._identifier(intent["taskId"], "invalid_task_id")
    exchange._identifier(intent["expectedVersion"], "invalid_task_version")
    return _bound_store(project_id, intent["planId"])


def _deletion_policy(project_id: str, intent: dict, *, lock: bool) -> profile_service.EffectiveProfileResponse:
    profile = _structural_policy(project_id, intent, lock=lock)
    if profile["profile"].get("allowTaskDeletion") is not True:
        raise exchange.ExchangeError("task_deletion_disabled", 403)
    return profile


def _structural_policy(project_id: str, intent: dict, *, lock: bool) -> profile_service.EffectiveProfileResponse:
    profile = profile_service.resolve(project_id, "managed-plan", intent["profileId"], lock=lock)
    if any(profile[field] != intent[field] for field in ("profileId", "profileVersion", "profileHash")):
        raise exchange.ExchangeError("policy_changed", 409)
    return profile


def _writable_project(store: FrappeExchangeStore, project_id: str, intent: dict, *, lock: bool) -> Document:
    project = store.read_project(project_id, for_update=lock)
    if not project.has_permission("write"):
        raise exchange.ExchangeError("forbidden", 403)
    if find_plan_binding(project.name, for_update=lock) != intent["planId"]:
        raise exchange.ExchangeError("plan_binding_mismatch", 409)
    return project


def _check_project_rollup_source(observed: Document, locked: Document) -> None:
    # Task.after_delete saves all Project columns through get_cached_doc().
    # Its nonlocking read must agree with the row that this transaction locked.
    current = locked.get_valid_dict(ignore_virtual=True)
    if observed.get_valid_dict(ignore_virtual=True) != current:
        raise exchange.ExchangeError("stale_project", 409)
    cached = frappe.get_cached_doc("Project", locked.name)
    if cached.get_valid_dict(ignore_virtual=True) != current:
        frappe.clear_document_cache("Project", locked.name)
        if frappe.get_cached_doc("Project", locked.name).get_valid_dict(ignore_virtual=True) != current:
            raise exchange.ExchangeError("stale_project", 409)


def _deletable_task(project_id: str, intent: dict, *, lock: bool) -> Document:
    try:
        task = frappe.get_doc("Task", intent["taskId"], for_update=lock)
    except frappe.DoesNotExistError as error:
        frappe.clear_messages()
        raise exchange.ExchangeError("task_not_deletable", 403) from error
    if task.project != project_id or not task.has_permission("read") or not task.has_permission("delete"):
        raise exchange.ExchangeError("task_not_deletable", 403)
    version = str(task.modified)
    if version != intent["expectedVersion"]:
        raise exchange.ExchangeError("stale_task", 409)
    if _protected(task, lock=lock):
        raise exchange.ExchangeError("task_deletion_protected", 409)
    return task


def _deletion_record(task: Document) -> exchange.DeletedTask:
    return {"taskId": task.name, "creation": str(task.creation), "previousVersion": str(task.modified)}


def _task_counter(task: Document) -> tuple[str, int, int]:
    pattern = task.meta.autoname or ""
    if pattern.startswith("naming_series:"):
        pattern = task.get("naming_series") or ""
    prefix_pattern, separator, hashes = pattern.rpartition(".")
    if not separator or set(hashes) != {"#"} or "#" in prefix_pattern:
        raise exchange.ExchangeError("task_name_series_unsupported", 409)
    # Resolve only the length to keep the original date prefix of an old Task.
    prefix_length = len(parse_naming_series(prefix_pattern, doc=task))
    prefix, counter = task.name[:prefix_length], task.name[prefix_length:]
    if not prefix or len(counter) < len(hashes) or not counter.isascii() or not counter.isdecimal():
        raise exchange.ExchangeError("task_name_series_unsupported", 409)
    return prefix, int(counter), len(hashes)


def _protected(task: Document, *, lock: bool) -> bool:
    if (
        task.status != "Open" or task.docstatus != 0 or not task.creation
        or any(task.get(field) for field in _PROTECTED_FIELDS)
        or any(task.get(field.fieldname) for field in task.meta.get_table_fields())
    ):
        return True
    references = (
        ("Task", {"parent_task": task.name}),
        ("Task Depends On", {"task": task.name}),
        ("ToDo", {"reference_type": "Task", "reference_name": task.name}),
        ("Comment", {"reference_doctype": "Task", "reference_name": task.name, "comment_type": "Comment"}),
        ("Communication", {"reference_doctype": "Task", "reference_name": task.name}),
        ("Communication Link", {"link_doctype": "Task", "link_name": task.name}),
        ("File", {"attached_to_doctype": "Task", "attached_to_name": task.name}),
        ("Timesheet Detail", {"task": task.name}),
    )
    if any(frappe.db.get_value(doctype, filters, for_update=lock) for doctype, filters in references):
        return True
    dinext_references = (
        ("Project Workload Assignment", {"task": task.name}),
        ("User Timesheet Position", {"document_type": "Task", "document_name": task.name}),
        ("Project Deliverable Structure", {"element_type": "Task", "element": task.name}),
    )
    if any(frappe.db.exists("DocType", doctype) and frappe.db.get_value(doctype, filters, for_update=lock)
           for doctype, filters in dinext_references):
        return True
    return bool(get_linked_docs(task) or get_dynamic_linked_docs(task))


def _sign(project_id: str, intent: dict, deletion: exchange.DeletedTask,
          profile: profile_service.EffectiveProfileResponse, valid_until: int) -> str:
    return _sign_structure("delete", project_id, intent, deletion, profile, valid_until)


def _sign_structure(action: str, project_id: str, intent: dict, details: object,
                    profile: profile_service.EffectiveProfileResponse, valid_until: int) -> str:
    secret = frappe.conf.get("encryption_key")
    if not isinstance(secret, str) or not secret:
        code = "deletion_signing_unavailable" if action == "delete" else "creation_signing_unavailable"
        raise exchange.ExchangeError(code, 409)
    versions = {alias: catalog["version"] for alias, catalog in profile["catalogs"].items()}
    proof = exchange._digest([
        f"managed-{action}-v1", frappe.local.site, frappe.session.user, project_id, intent, details,
        profile["templateVersion"], profile["rulesVersion"], versions, valid_until,
    ])
    return hmac.digest(secret.encode("utf-8"), bytes.fromhex(proof), "sha256").hex()
