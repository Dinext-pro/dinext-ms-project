"""Bind a real Project and read the scoped snapshot used by the desktop add-in."""

import hashlib
import json
from collections.abc import Iterable
from datetime import datetime, timedelta, timezone
from typing import TypedDict
from uuid import uuid4

import frappe
from frappe.model.document import Document

from dinext_msproject import exchange, profile_service, rules
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_profile_fields import task_fields
from dinext_msproject.frappe_schedule import check_assignment_read, read_derivation_base, save_field_revision
from dinext_msproject.frappe_store import PLAN_BINDING, FrappeExchangeStore, check_project_rollup_source, find_plan_binding

_DEFAULT_SNAPSHOT_TTL = 3600
_BATCH_FIELDS = ("schemaVersion", "baseRevision", "batchId", "operations")
_PROFILE_FIELDS = ("profileId", "profileVersion", "templateVersion", "profileHash", "rulesVersion")
_CONTEXT_FIELDS = (*_PROFILE_FIELDS, "planId", "siteId", "userId", "catalogVersions")


class TaskTypeSnapshot(TypedDict):
    field: str
    catalog: str
    values: dict[str, str | None]
    editableTaskIds: list[str]


class _ManagedSnapshotOptions(TypedDict, total=False):
    taskTypes: TaskTypeSnapshot
    assignmentOptions: list[dict]
    durationOptions: dict
    taskMoveScheduleRevisionId: str


class ManagedPlanSnapshot(_ManagedSnapshotOptions):
    snapshot: exchange.Snapshot
    planId: str
    siteId: str
    userId: str
    serverTime: str
    validFrom: str
    validUntil: str
    canWriteProject: bool
    editableTaskIds: list[str]
    effectiveProfile: profile_service.EffectiveProfileResponse


@frappe.whitelist(methods=["POST"])
def bind(project_id: str, plan_id: str | None = None):
    """Bind one managed plan under the native permission to modify the Project."""
    try:
        store = FrappeExchangeStore()
        store.read_project(project_id)
        project = store.read_project(project_id, for_update=True)
        if not project.has_permission("write"):
            raise exchange.ExchangeError("forbidden", 403)

        current = find_plan_binding(project.name, for_update=True)
        if plan_id is not None and plan_id != current:
            raise exchange.ExchangeError("plan_binding_mismatch", 409)
        if current is None:
            current = str(uuid4())
            frappe.get_doc({"doctype": PLAN_BINDING, "project": project.name, "plan_id": current}).insert(
                ignore_permissions=True
            )
        return {"projectId": project.name, "planId": current}
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["GET"])
def plan_snapshot(
    project_id: str, plan_id: str, profile_id: str | None = None, include_assignment_options: bool = False,
) -> ManagedPlanSnapshot | dict[str, str]:
    """Pin the effective profile, catalogs and plan revision for an authorized client."""
    try:
        store = _bound_store(project_id, plan_id)
        project = store.read_project(project_id)
        profile = profile_service.resolve(project.name, "managed-plan", profile_id)
        snapshot = exchange.snapshot(store, project.name, include_creation=True)
        now = datetime.now(timezone.utc)
        ttl = frappe.conf.get("dinext_msproject_snapshot_ttl_seconds", _DEFAULT_SNAPSHOT_TTL)
        if type(ttl) is not int or ttl <= 0:
            raise exchange.ExchangeError("snapshot_expiry_not_configured", 409)
        can_write = bool(project.has_permission("write"))
        task_ids = [task["taskId"] for task in snapshot["tasks"]]
        result: ManagedPlanSnapshot = {
            "snapshot": snapshot,
            "planId": plan_id,
            "siteId": frappe.local.site,
            "userId": frappe.session.user,
            "serverTime": now.isoformat(),
            "validFrom": now.isoformat(),
            "validUntil": (now + timedelta(seconds=ttl)).isoformat(),
            "canWriteProject": can_write,
            "editableTaskIds": store.editable_task_ids(project.name, task_ids) if can_write else [],
            "effectiveProfile": profile,
        }
        if type_mapping := _type_mapping(profile):
            field, alias = type_mapping
            catalog_ids = {entry["id"] for entry in profile["catalogs"][alias]["entries"]}
            values = {task_id: value for task_id, value in store.visible_task_types(project.name, task_ids).items()
                      if value is None or value in catalog_ids}
            result["taskTypes"] = {
                "field": field, "catalog": alias, "values": values,
                "editableTaskIds": store.editable_task_ids(project.name, values, field="type") if can_write else [],
            }
            if store.revision(project.name) != snapshot["revision"]:
                raise exchange.ExchangeError("stale_snapshot", 409)
        if include_assignment_options and can_write and profile["profile"].get("allowAssignments") is True:
            from dinext_msproject.api.managed_assignment import assignment_snapshot_options

            options = assignment_snapshot_options(project.name, snapshot["revision"], profile["profileHash"])
            if options is not None:
                result["assignmentOptions"] = options
        if can_write and profile["profile"].get("allowDurationChanges") is True:
            from dinext_msproject.api.managed_duration import duration_snapshot_options

            if duration := duration_snapshot_options(store, project.name, snapshot["revision"]):
                result["durationOptions"] = duration
        if can_write and profile["profile"].get("allowTaskMove") is True:
            from dinext_msproject.api.managed_move import task_move_schedule_revision

            if revision := task_move_schedule_revision(project.name, snapshot["revision"]):
                result["taskMoveScheduleRevisionId"] = revision
        return result
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def apply_batch(project_id: str, batch: dict | str):
    """Validate the current managed policy and save task changes and receipt together."""
    savepoint = "dinext_msproject_managed_apply"
    frappe.db.savepoint(savepoint)
    try:
        context, operations = _split_batch(batch)
        store = _bound_store(project_id, context["planId"])
        # Publication obtains this lock before locking its sample task rows.
        try:
            profile = profile_service.resolve(project_id, "managed-plan", context["profileId"], lock=True)
            policy_error = None
        except exchange.ExchangeError as error:
            profile = None
            policy_error = error

        prepared_revision = None
        edits: dict[str, exchange.TaskChanges] = {}

        def validate(pending: list[tuple[exchange.TaskRecord, exchange.TaskChanges]]) -> None:
            nonlocal prepared_revision
            project = store.read_project(project_id, for_update=True)
            if not project.has_permission("write"):
                raise exchange.ExchangeError("forbidden", 403)
            if policy_error is not None:
                raise policy_error
            assert profile is not None
            _validate_policy(context, profile)
            _validate_changes(profile, pending)
            _validate_task_rules(store, profile, pending)
            for task, requested in pending:
                if changed := exchange.changed_task_fields(task, requested):
                    edits[task.task_id] = changed
            if edits:
                check_project_rollup_source(store.read_project(project_id), project)
                if schedule_base := read_derivation_base(project_id, operations["baseRevision"]):
                    prepared_revision = project, schedule_base

        result = exchange.apply_batch(store, project_id, operations, context=context, validate=validate, allow_task_type=True)
        if prepared_revision is not None and result["revision"] != operations["baseRevision"]:
            project, schedule_base = prepared_revision
            save_field_revision(store, project, schedule_base, edits, result["revision"])
        return result
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)
    except frappe.PermissionError:
        frappe.db.rollback(save_point=savepoint)
        frappe.clear_last_message()
        return _error(exchange.ExchangeError("native_write_forbidden", 403))
    except frappe.ValidationError:
        frappe.db.rollback(save_point=savepoint)
        frappe.clear_last_message()
        return _error(exchange.ExchangeError("native_write_rejected", 422))


@frappe.whitelist(methods=["GET"])
def identity(project_id: str, plan_id: str) -> dict[str, str]:
    """Check the binding and signed-in actor independently of the current managed profile."""
    try:
        _bound_store(project_id, plan_id)
        return {
            "projectId": project_id, "planId": plan_id, "siteId": frappe.local.site, "userId": frappe.session.user,
        }
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["GET"])
def receipt(project_id: str, plan_id: str, batch_id: str):
    try:
        result = exchange.receipt(_bound_store(project_id, plan_id), project_id, batch_id)
        if result and "assignment" in result:
            check_assignment_read(result["assignment"]["assignmentId"])
        return result if result is not None else _error(exchange.ExchangeError("receipt_missing", 404))
    except exchange.ExchangeError as error:
        return _error(error)


def _split_batch(batch: dict | str) -> tuple[dict, dict]:
    try:
        frozen = batch if isinstance(batch, str) else json.dumps(
            batch, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False
        )
        digest = hashlib.sha256(frozen.encode("utf-8")).hexdigest()
        batch = json.loads(frozen, object_pairs_hook=_unique_fields)
    except (ValueError, TypeError, RecursionError) as error:
        raise exchange.ExchangeError("invalid_managed_batch", 422) from error
    if not isinstance(batch, dict) or set(batch) != set((*_BATCH_FIELDS, *_CONTEXT_FIELDS)):
        raise exchange.ExchangeError("invalid_managed_batch", 422)
    if batch["siteId"] != frappe.local.site or batch["userId"] != frappe.session.user:
        raise exchange.ExchangeError("forbidden", 403)
    profile_service._validate_id(batch["profileId"])
    versions = batch["catalogVersions"]
    if (
        any(type(batch[key]) is not int or batch[key] < 1 for key in ("profileVersion", "templateVersion"))
        or not all(_is_digest(batch[key]) for key in ("profileHash", "rulesVersion"))
        or not isinstance(versions, dict) or len(versions) > 256
        or not all(exchange._valid_line(key) and _is_digest(value) for key, value in versions.items())
    ):
        raise exchange.ExchangeError("invalid_managed_batch", 422)
    context = {key: batch[key] for key in _CONTEXT_FIELDS}
    context["requestSha256"] = digest
    return context, {key: batch[key] for key in _BATCH_FIELDS}


def _unique_fields(pairs: list[tuple[str, object]]) -> dict:
    fields = dict(pairs)
    if len(fields) != len(pairs):
        raise ValueError("Duplicate JSON field")
    return fields


def _is_digest(value: object) -> bool:
    return isinstance(value, str) and len(value) == 64 and all(digit in "0123456789abcdef" for digit in value)


def _validate_policy(context: dict, profile: profile_service.EffectiveProfileResponse) -> None:
    catalog_versions = {key: entry["version"] for key, entry in profile["catalogs"].items()}
    if any(context[key] != profile[key] for key in _PROFILE_FIELDS) or context["catalogVersions"] != catalog_versions:
        raise exchange.ExchangeError("policy_changed", 409)


def _type_mapping(profile: profile_service.EffectiveProfileResponse) -> tuple[str, str] | None:
    mappings = [item for item in profile["profile"]["mappings"]
                if item["source"]["field"] == "type" and item["direction"] == "both" and item.get("transform")]
    if len(mappings) != 1:
        return None
    item = mappings[0]
    return item["target"]["field"], item["transform"]["catalog"]


def _validate_changes(
    profile: profile_service.EffectiveProfileResponse, pending: list[tuple[exchange.TaskRecord, exchange.TaskChanges]],
) -> None:
    if any("title" in changes for _, changes in pending):
        _validate_title_policy(profile)
    type_updates = [(task, changes["typeId"]) for task, changes in pending if "typeId" in changes]
    if type_updates:
        mapping = _type_mapping(profile)
        if mapping is None:
            raise exchange.ExchangeError("task_type_not_managed", 403)
        catalog_ids = {entry["id"] for entry in profile["catalogs"][mapping[1]]["entries"]}
        for task, type_id in type_updates:
            if task.type_id is not None and task.type_id not in catalog_ids:
                raise exchange.ExchangeError("task_type_not_readable", 403)
            if type_id is not None and type_id not in catalog_ids:
                raise exchange.ExchangeError("unknown_catalog_value", 422)


def _validate_title_policy(profile: profile_service.EffectiveProfileResponse) -> None:
    if not any(
        item["source"]["field"] == "subject" and item["direction"] in ("import", "both")
        for item in profile["profile"]["mappings"]
    ):
        raise exchange.ExchangeError("title_not_managed", 403)


def _validate_task_rules(
    store: FrappeExchangeStore, profile: profile_service.EffectiveProfileResponse,
    pending: list[tuple[exchange.TaskRecord, exchange.TaskChanges]],
) -> None:
    fields = {"title": "subject", "typeId": "type"}
    _validate_document_rules(profile, (
        (store.editable_document(task), {fields[key]: value for key, value in changes.items()})
        for task, changes in pending
    ))


def _validate_document_rules(
    profile: profile_service.EffectiveProfileResponse, documents: Iterable[tuple[Document, dict[str, object]]],
) -> None:
    definition = profile["profile"]
    active_rules = definition.get("rules", [])
    if not active_rules:
        return
    inputs = {rule["field"] for rule in active_rules}
    inputs.update(rule["parameters"]["field"] for rule in active_rules if rule["operator"] == "requiredWhen")
    mappings = [item for item in definition["mappings"] if item["key"] in inputs]
    readable = task_fields()
    for document, proposed in documents:
        values = {}
        for item in mappings:
            field = item["source"]["field"]
            if field not in readable:
                raise exchange.ExchangeError("rule_context_missing", 403)
            value = proposed.get(field, document.get(field))
            if readable[field].kind == "flag" and value is not None:
                value = bool(value)
            if transform := item.get("transform"):
                value = rules.catalog_lookup(profile["catalogs"][transform["catalog"]]["entries"], value,
                                             import_to_dinext=False)
            values[item["key"]] = value
        if any(issue["severity"] == "block" for issue in rules.evaluate_rules(active_rules, values, online=True)):
            raise exchange.ExchangeError("profile_rule_blocked", 422)


def _bound_store(project_id: str, plan_id: str) -> FrappeExchangeStore:
    store = FrappeExchangeStore(plan_id=plan_id)
    project = store.read_project(project_id)
    if not plan_id or find_plan_binding(project.name) != plan_id:
        raise exchange.ExchangeError("plan_binding_mismatch", 409)
    return store
