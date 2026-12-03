"""Freeze an explicitly selected, unscheduled internal draft for the native writer."""

import hashlib
import json
from uuid import uuid4

import frappe

from dinext_msproject import exchange, profile_service
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.mpp_export import draft_manifest

_EXPORT = "MS Project Export Snapshot"
_POLICY_FIELDS = ("profileId", "profileVersion", "templateVersion", "profileHash", "rulesVersion")
_SCHEDULE_FIELDS = (
    "parent_task", "is_group", "is_milestone", "exp_start_date", "exp_end_date", "expected_time",
    "act_start_date", "act_end_date", "actual_time", "progress", "duration", "start", "type", "is_template",
)


@frappe.whitelist(methods=["POST"])
def start_draft_export(
    project_id: str, request_id: str, source_revision: str, confirmed_draft: bool, profile_id: str | None = None,
):
    savepoint = "dinext_msp_draft_export"
    frappe.db.savepoint(savepoint)
    try:
        store = FrappeExchangeStore()
        store.read_project(project_id)
        if not frappe.has_permission("Task", "export"):
            raise exchange.ExchangeError("forbidden", 403)
        if confirmed_draft is not True:
            raise exchange.ExchangeError("draft_confirmation_required", 422)
        request_id = exchange._uuid(request_id)
        profile = profile_service.resolve(project_id, "internal-export", profile_id, lock=True)
        _check_profile(profile["profile"])
        request_key = exchange._digest([frappe.local.site, store.actor, project_id, request_id])
        policy = {key: profile[key] for key in _POLICY_FIELDS}
        with store.write_scope(project_id):
            if store.revision(project_id) != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            rows = _read_draft_tasks(store, project_id)
            previous = frappe.db.get_value(_EXPORT, request_key, ["source_revision", "policy_json", "manifest_json"],
                                           as_dict=True, for_update=True)
            if previous is not None:
                if previous.source_revision != source_revision or json.loads(previous.policy_json) != policy:
                    raise exchange.ExchangeError("request_id_reused", 409)
                manifest = previous.manifest_json
            else:
                manifest = draft_manifest(str(uuid4()), rows)
                frappe.get_doc({
                    "doctype": _EXPORT, "request_key": request_key, "project": project_id,
                    "actor": store.actor, "source_revision": source_revision, "policy_json": json.dumps(policy),
                    "manifest_json": manifest,
                }).insert(ignore_permissions=True)
        return {
            "sourceRevision": source_revision,
            "policy": policy,
            "manifest": manifest,
            "manifestSha256": hashlib.sha256(manifest.encode("utf-8")).hexdigest(),
        }
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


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
        if not task.has_permission("read"):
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
