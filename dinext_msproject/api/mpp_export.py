"""Freeze a native MPP export at a specific Dinext revision."""

import hashlib
import json
from typing import TypedDict
from uuid import uuid4

import frappe
from frappe.permissions import can_export

from dinext_msproject import exchange, profile_service
from dinext_msproject.api import mpp
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.mpp_export import (
    CONTRACTOR_PROJECTION_VERSION,
    contractor_schedule_manifest,
    draft_manifest,
    schedule_manifest,
)

_EXPORT = "MS Project Export Snapshot"
_CONTRACTOR_EXPORTER = "MS Project Contractor Exporter"
_POLICY_FIELDS = ("profileId", "profileVersion", "templateVersion", "profileHash", "rulesVersion")
_SCHEDULE_FIELDS = (
    "parent_task", "is_group", "is_milestone", "exp_start_date", "exp_end_date", "expected_time",
    "act_start_date", "act_end_date", "actual_time", "progress", "duration", "start", "type", "is_template",
)


class _ExportPolicy(TypedDict):
    profileId: str
    profileVersion: int
    templateVersion: int
    profileHash: str
    rulesVersion: str


class _ExportResult(TypedDict):
    sourceRevision: str
    policy: _ExportPolicy
    manifest: str
    manifestSha256: str


class _ScheduleExportResult(_ExportResult):
    scheduleRevisionId: str


@frappe.whitelist(methods=["POST"])
def start_draft_export(
    project_id: str, request_id: str, source_revision: str, confirmed_draft: bool, profile_id: str | None = None,
):
    savepoint = "dinext_msp_draft_export"
    frappe.db.savepoint(savepoint)
    try:
        store = _authorized_store(project_id)
        if confirmed_draft is not True:
            raise exchange.ExchangeError("draft_confirmation_required", 422)
        request_id = exchange._uuid(request_id)
        profile = profile_service.resolve(project_id, "internal-export", profile_id, lock=True)
        _check_profile(profile["profile"])
        policy = {key: profile[key] for key in _POLICY_FIELDS}
        with store.write_scope(project_id):
            if store.revision(project_id) != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            rows = _read_draft_tasks(store, project_id)
            manifest = _freeze(store, project_id, request_id, source_revision, policy,
                               lambda edition: draft_manifest(edition, rows))
        return _result(source_revision, policy, manifest)
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


@frappe.whitelist(methods=["POST"])
def start_schedule_export(
    project_id: str, request_id: str, schedule_revision_id: str, source_revision: str, profile_id: str | None = None,
) -> _ScheduleExportResult | dict[str, str]:
    return _start_schedule_export(project_id, request_id, schedule_revision_id, source_revision, profile_id)


@frappe.whitelist(methods=["POST"])
def start_contractor_schedule_export(
    project_id: str, request_id: str, schedule_revision_id: str, source_revision: str,
    confirmed_draft: bool = False, profile_id: str | None = None,
) -> _ScheduleExportResult | dict[str, str]:
    """Freeze a sanitized contractor copy of a confirmed draft schedule revision."""
    return _start_schedule_export(project_id, request_id, schedule_revision_id, source_revision, profile_id,
                                  contractor=True, confirmed_draft=confirmed_draft)


def _start_schedule_export(
    project_id: str, request_id: str, schedule_revision_id: str, source_revision: str, profile_id: str | None,
    *, contractor: bool = False, confirmed_draft: bool = False,
) -> _ScheduleExportResult | dict[str, str]:
    savepoint = "dinext_msp_schedule_export"
    frappe.db.savepoint(savepoint)
    try:
        store = _authorized_store(project_id)
        if contractor:
            _require_contractor_export(store.actor)
            if confirmed_draft is not True:
                raise exchange.ExchangeError("draft_confirmation_required", 422)
        request_id = exchange._uuid(request_id)
        schedule_revision_id = exchange._uuid(schedule_revision_id)
        purpose = "contractor-export" if contractor else "internal-export"
        profile = profile_service.resolve(project_id, purpose, profile_id, lock=True)
        if profile["profile"]["mappings"] or profile["profile"].get("rules"):
            raise exchange.ExchangeError("unsupported_schedule_profile", 422)
        if contractor and profile["profile"]["template"] != {"id": purpose, "version": 1}:
            raise exchange.ExchangeError("unsupported_schedule_profile", 422)
        policy = {key: profile[key] for key in _POLICY_FIELDS}
        with store.write_scope(project_id):
            if store.revision(project_id) != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            schedule = mpp.revision_schedule(project_id, schedule_revision_id, lock=True, require_task_export=True)
            if schedule["sourceRevision"] != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            inputs = {**policy, "scheduleRevisionId": schedule_revision_id, "scheduleHash": schedule["scheduleHash"]}
            if contractor:
                inputs.update(purpose=purpose, contractorProjectionVersion=CONTRACTOR_PROJECTION_VERSION)
            build_manifest = contractor_schedule_manifest if contractor else schedule_manifest
            manifest = _freeze(store, project_id, request_id, source_revision, inputs,
                               lambda edition: build_manifest(edition, schedule["recalculated"]))
        return {**_result(source_revision, policy, manifest), "scheduleRevisionId": schedule_revision_id}
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


def _require_contractor_export(actor: str) -> None:
    # Frappe reports every role for Administrator. External issue requires a
    # persisted assignment, and a role revocation must also block frozen retries.
    if not frappe.db.exists("Role", {"name": _CONTRACTOR_EXPORTER, "disabled": 0}) or not frappe.db.exists(
        "Has Role", {"parenttype": "User", "parentfield": "roles", "parent": actor, "role": _CONTRACTOR_EXPORTER},
    ):
        raise exchange.ExchangeError("forbidden", 403)


def _authorized_store(project_id: str) -> FrappeExchangeStore:
    store = FrappeExchangeStore()
    store.read_project(project_id)
    if not frappe.has_permission("Task", "export") and not can_export("Task", is_owner=True):
        raise exchange.ExchangeError("forbidden", 403)
    return store


def _freeze(store, project_id, request_id, source_revision, inputs, make_manifest):
    request_key = exchange._digest([frappe.local.site, store.actor, project_id, request_id])
    previous = frappe.db.get_value(_EXPORT, request_key, ["source_revision", "policy_json", "manifest_json"],
                                   as_dict=True, for_update=True)
    if previous is not None:
        if previous.source_revision != source_revision or json.loads(previous.policy_json) != inputs:
            raise exchange.ExchangeError("request_id_reused", 409)
        return previous.manifest_json
    manifest = make_manifest(str(uuid4()))
    frappe.get_doc({
        "doctype": _EXPORT, "request_key": request_key, "project": project_id,
        "actor": store.actor, "source_revision": source_revision, "policy_json": json.dumps(inputs),
        "manifest_json": manifest,
    }).insert(ignore_permissions=True)
    return manifest


def _result(source_revision, policy, manifest):
    return {
        "sourceRevision": source_revision,
        "policy": policy,
        "manifest": manifest,
        "manifestSha256": hashlib.sha256(manifest.encode("utf-8")).hexdigest(),
    }


def _check_profile(profile: dict) -> None:
    # The native draft writer accepts task names. Other mappings and rules need
    # their own projection and verification before a draft can be frozen.
    if profile["mappings"] or profile.get("rules"):
        raise exchange.ExchangeError("unsupported_draft_profile", 422)


def _read_draft_tasks(store: FrappeExchangeStore, project_id: str) -> list[tuple[str, str]]:
    visible = store.visible_tasks(project_id)
    if len(visible) != frappe.db.count("Task", {"project": project_id}):
        raise exchange.ExchangeError("export_scope_incomplete", 403)
    tasks = []
    for row in visible:
        task = frappe.get_doc("Task", row.task_id, for_update=True)
        if not task.has_permission("read") or not task.has_permission("export"):
            raise exchange.ExchangeError("export_scope_incomplete", 403)
        tables = task.meta.get_table_fields()
        if (
            any(task.get(field) for field in _SCHEDULE_FIELDS)
            or any(task.get(field.fieldname) for field in tables)
            or task.status not in ("Open", "", None)
        ):
            raise exchange.ExchangeError("unsupported_draft_tasks", 422)
        tasks.append(task)
    assignment = "Project Workload Assignment"
    if tasks and frappe.db.exists("DocType", assignment) and frappe.db.exists(
        assignment, {"task": ["in", [task.name for task in tasks]]}
    ):
        raise exchange.ExchangeError("unsupported_draft_tasks", 422)
    return [(task.name, task.subject) for task in sorted(tasks, key=lambda task: (task.lft or 0, task.name))]
