"""Validate an unsaved native Project for the initial MPP import."""

from contextlib import contextmanager

import frappe
from frappe.model import get_permitted_fields
from frappe.model.naming import validate_name
from frappe.model.workflow import get_workflow, get_workflow_name

from dinext_msproject.exchange import ExchangeError, _identifier

_FIELDS = {
    "projectName": "project_name",
    "company": "company",
    "projectType": "project_type",
    "paymentScheme": "custom_payment_scheme",
}
_LINKS = {"company": "Company", "project_type": "Project Type", "custom_payment_scheme": "Project Payment Scheme"}
_REQUIRED = {"projectName", "company"}
_NOTIFICATION_DOCTYPES = ("Project", "Task", "File", "Raven Channel", "Workflow Task", "Workflow Action", "ToDo")


def parse_intent(value: dict) -> dict[str, str | None]:
    if not isinstance(value, dict) or not _REQUIRED <= value.keys() <= _FIELDS.keys():
        raise ExchangeError("invalid_project_intent", 422)
    intent = {field: value.get(field) for field in _FIELDS}
    for field, supplied in intent.items():
        if supplied is not None or field in _REQUIRED:
            intent[field] = _identifier(supplied, "invalid_project_intent").strip()
    return intent


def target(project) -> dict[str, str | None]:
    return {"kind": "new", **{key: project.get(field) or None for key, field in _FIELDS.items()}}


def _canonical_link(doctype: str, name: str) -> str:
    try:
        linked = frappe.get_doc(doctype, name)
    except frappe.DoesNotExistError as error:
        frappe.clear_last_message()
        raise ExchangeError("target_link_not_available", 403) from error
    if not (linked.has_permission("read") or linked.has_permission("select")):
        raise ExchangeError("target_link_not_available", 403)
    return linked.name


def prepare(intent: dict[str, str | None]):
    if frappe.session.user == "Guest" or not (
        frappe.has_permission("Project", "create") and frappe.has_permission("Task", "create")
    ):
        raise ExchangeError("forbidden", 403)
    project = frappe.new_doc("Project")
    writable = set(get_permitted_fields("Project", permission_type="write"))
    for key, fieldname in _FIELDS.items():
        field = project.meta.get_field(fieldname)
        if not field:
            if intent[key] is not None:
                raise ExchangeError("invalid_project_intent", 422)
            continue
        value = intent[key] or project.get(fieldname)
        if value is None or value == "":
            continue
        if fieldname not in writable or field.read_only:
            raise ExchangeError("target_fields_not_writable", 403)
        if fieldname in _LINKS:
            if field.fieldtype != "Link" or field.options != _LINKS[fieldname]:
                raise ExchangeError("target_project_schema_unsupported", 409)
            value = _canonical_link(field.options, value)
        project.set(fieldname, value)
    if project._get_missing_mandatory_fields():
        raise ExchangeError("target_project_fields_required", 422)
    if any(project.get(key) for key in ("project_template", "sales_order", "users", "custom_ts_details", "monitor_progress")):
        raise ExchangeError("target_project_defaults_not_empty", 409)
    if (project.meta.autoname or "").lower() == "prompt":
        try:
            project.name = validate_name("Project", project.project_name)
        except (frappe.NameError, frappe.ValidationError) as error:
            frappe.clear_last_message()
            raise ExchangeError("invalid_project_intent", 422) from error
    if not project.has_permission("create"):
        raise ExchangeError("forbidden", 403)
    return project


def already_exists(project, *, lock: bool = False) -> bool:
    return bool(frappe.db.get_value("Project", {"project_name": project.project_name}, "name", for_update=lock)
                or ((project.meta.autoname or "").lower() == "prompt"
                    and frappe.db.get_value("Project", project.name, "name", for_update=lock)))


def context(project) -> tuple[dict, str | None]:
    workflow = get_workflow("Project") if get_workflow_name("Project") else None
    state = workflow.states[0] if workflow and workflow.states else None
    pin = {"target": target(project), "naming": [project.meta.autoname, project.get("naming_series")],
           "projectDates": [str(project.get(field) or "") for field in ("expected_start_date", "expected_end_date")],
           "workflow": [workflow.name, str(workflow.modified), workflow.workflow_state_field, state.state] if state else None}
    if workflow and (not state or str(state.doc_status) != "0"):
        return pin, "target_not_draft"
    if state and workflow.send_email_alert and state.get("send_email") and not _dinext_workflow_active():
        return pin, "target_notification_enabled"
    if frappe.db.exists("Notification", {"enabled": 1, "document_type": ("in", _NOTIFICATION_DOCTYPES),
                                        "channel": ("in", ("Email", "Slack", "SMS")),
                                        "event": ("in", ("New", "Save", "Value Change", "Method"))}):
        return pin, "target_notification_enabled"
    return pin, None


def _dinext_workflow_active() -> bool:
    if "dinext_common" not in frappe.get_installed_apps():
        return False
    from dinext_common.workflow_approval.lifecycle import is_engine_enabled
    from dinext_common.workflow_approval.scenarios import service

    return is_engine_enabled() and service.is_ready() and service.supports_doctype("Project")


@contextmanager
def suppress_mail():
    # Dinext's workflow can schedule mail after commit; its request flag keeps
    # the approval projections but marks their deliveries as skipped.
    previous = {key: frappe.flags.get(key) for key in ("mute_emails", "suppress_workflow_mail")}
    frappe.flags.mute_emails = True
    frappe.flags.suppress_workflow_mail = True
    try:
        yield
    finally:
        frappe.flags.update(previous)
