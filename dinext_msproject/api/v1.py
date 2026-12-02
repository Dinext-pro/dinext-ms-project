"""Frappe endpoints for the first task exchange format."""

import frappe
from frappe.model import get_permitted_fields

from dinext_msproject import exchange, profiles
from dinext_msproject.frappe_store import FrappeExchangeStore


def _error(error: exchange.ExchangeError) -> dict[str, str]:
    frappe.response["http_status_code"] = error.status
    return {"code": error.code}


@frappe.whitelist(methods=["GET"])
def snapshot(project_id: str) -> exchange.Snapshot | dict[str, str]:
    try:
        return exchange.snapshot(FrappeExchangeStore(), project_id)
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def apply_batch(project_id: str, batch: dict) -> exchange.Receipt | dict[str, str]:
    savepoint = "dinext_msproject_apply"
    frappe.db.savepoint(savepoint)
    try:
        return exchange.apply_batch(FrappeExchangeStore(), project_id, batch)
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


@frappe.whitelist(methods=["GET"])
def receipt(project_id: str, batch_id: str) -> exchange.Receipt | dict[str, str]:
    try:
        result = exchange.receipt(FrappeExchangeStore(), project_id, batch_id)
        return result if result is not None else _error(exchange.ExchangeError("receipt_missing", 404))
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def preview_profile(profile: dict) -> profiles.ProfilePreview | dict[str, str]:
    if "System Manager" not in frappe.get_roles():
        return _error(exchange.ExchangeError("forbidden", 403))
    meta = frappe.get_meta("Task")
    readable = set(get_permitted_fields("Task", permission_type="read"))
    writable = set(get_permitted_fields("Task", permission_type="write"))
    types = {
        "Data": "text", "Select": "text", "Link": "code", "Check": "flag",
        "Int": "number", "Float": "number", "Date": "date",
    }

    def field(name: str) -> profiles.TaskField | None:
        info = meta.get_field(name)
        if not info or name not in readable or info.fieldtype not in types:
            return None
        return profiles.TaskField(
            kind=types[info.fieldtype],
            can_write=name in writable and not info.read_only,
            external=name == "subject" and not info.hidden,
        )

    return profiles.preview(profile, field)
