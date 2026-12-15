"""Frappe endpoints for the first task exchange format."""

import frappe

from dinext_msproject import exchange, profiles
from dinext_msproject.frappe_profile_fields import task_fields
from dinext_msproject.frappe_store import FrappeExchangeStore, find_plan_binding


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
    store = FrappeExchangeStore()

    def require_unbound_project(_pending: list[tuple[exchange.TaskRecord, exchange.TaskChanges]]) -> None:
        # Match bind's Project lock after Task rows are locked. A locking read
        # sees bindings committed after the request's initial receipt lookup.
        project = store.read_project(project_id, for_update=True)
        if find_plan_binding(project.name, for_update=True) is not None:
            raise exchange.ExchangeError("managed_context_required", 409)

    try:
        return exchange.apply_batch(store, project_id, batch, validate=require_unbound_project)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("exchange_busy", 503))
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
    return profiles.preview(profile, task_fields().get)
