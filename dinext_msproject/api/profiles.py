"""Profile editor and permitted-runtime APIs."""

import frappe

from dinext_msproject import profile_service as service
from dinext_msproject.api.v1 import _error
from dinext_msproject.exchange import ExchangeError


def _run(function, *args, write=False):
    savepoint = "dinext_msproject_profile"
    if write:
        frappe.db.savepoint(savepoint)
    try:
        return function(*args)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        if not write:
            raise
        frappe.db.rollback()
        return _error(ExchangeError("profile_busy", 409))
    except ExchangeError as error:
        if write:
            frappe.db.rollback(save_point=savepoint)
        return _error(error)


@frappe.whitelist(methods=["GET"])
def catalog():
    return _run(service.catalog)


@frappe.whitelist(methods=["GET"])
def list_profiles():
    return _run(service.list_profiles)


@frappe.whitelist(methods=["GET"])
def get_profile(profile_id: str):
    return _run(service.get_profile, profile_id)


@frappe.whitelist(methods=["GET"])
def export_draft(profile_id: str):
    return _run(service.export_draft, profile_id)


@frappe.whitelist(methods=["POST"])
def save_draft(profile_id: str, draft: dict | str, expected_draft_revision: str | None = None):
    return _run(service.save_draft, profile_id, draft, expected_draft_revision, write=True)


@frappe.whitelist(methods=["POST"])
def preview(profile_id: str, sample_project_id: str | None = None, rollback_version: int | None = None):
    return _run(service.preview, profile_id, sample_project_id, rollback_version)


@frappe.whitelist(methods=["POST"])
def publish(profile_id: str, request_id: str, preview_token: str, expected_active_revision: str | None = None,
            sample_project_id: str | None = None):
    return _run(service.activate, profile_id, request_id, preview_token, expected_active_revision, sample_project_id,
                None, write=True)


@frappe.whitelist(methods=["POST"])
def rollback(profile_id: str, rollback_version: int, request_id: str, preview_token: str,
             expected_active_revision: str | None = None, sample_project_id: str | None = None):
    return _run(service.activate, profile_id, request_id, preview_token, expected_active_revision, sample_project_id,
                rollback_version, write=True)


@frappe.whitelist(methods=["GET"])
def resolve(project_id: str, purpose: str, profile_id: str | None = None) -> service.EffectiveProfileResponse | dict[str, str]:
    """Return the active profile and the readable catalogs for a project."""
    return _run(service.resolve, project_id, purpose, profile_id)
