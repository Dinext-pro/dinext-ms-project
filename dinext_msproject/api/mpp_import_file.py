"""Automatically inspect the file selected in the task tree."""

import json
from hashlib import sha256

import frappe
from frappe.core.api.file import get_max_file_size as get_system_max_file_size
from frappe.utils.file_manager import get_max_file_size
from redis.exceptions import LockError

from dinext_msproject import mpp_file_return
from dinext_msproject import mpp_import as importer
from dinext_msproject import profile_service
from dinext_msproject.api import mpp
from dinext_msproject.api.automatic_mpp_export import _require_oauth
from dinext_msproject.api.v1 import _error
from dinext_msproject.exchange import ExchangeError, _digest, _uuid
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.mpp_project_2019 import extract_native_mpp, native_deadline, probe_build, project_lock

_STABLE_REJECTIONS = {"wrong_format", "unsupported_mpp_format", "corrupt_mpp", "password_protected"}


@frappe.whitelist(methods=["GET"])
def profiles(project_id: str) -> dict:
    try:
        _require_oauth()
        project = mpp_file_return.writable_project(FrappeExchangeStore(), project_id)
        if mpp_file_return.has_tasks(project.name):
            return {"defaultProfileId": None, "profiles": [], "updateExisting": True}
        mpp._authorize(project_id)
        default = profile_service.resolve(project.name, "initial-import", None)
        choices = []
        for row in frappe.get_all(profile_service.PROFILE, filters={"purpose": "initial-import", "active_version": [">", 0]},
                                  fields=["name", "label"], order_by="label asc, name asc"):
            try:
                profile_service.resolve(project.name, "initial-import", row.name)
            except ExchangeError as error:
                if error.code not in ("profile_not_available", "profile_incompatible"):
                    raise
            else:
                choices.append({"id": row.name, "label": row.label})
        return {"defaultProfileId": default["profileId"], "profiles": choices}
    except ExchangeError as error:
        return _error(error)


def _authorized_source(project_id: str, source_name: str, source_base64: str) -> bytes:
    _require_oauth()
    mpp_file_return.writable_project(FrappeExchangeStore(), project_id)
    return importer.decode_upload(source_base64, source_name, max_bytes=min(get_max_file_size(), get_system_max_file_size()))


def _inspection(project_id: str, source: bytes, *, allow_read: bool, deadline: float | None = None) -> dict:
    digest = sha256(source).hexdigest()
    if not importer.has_native_header(source):
        return {"schemaVersion": 1, "status": "wrong_format", "sourceSha256": digest}
    deadline = native_deadline() if deadline is None else deadline
    key = "msp:import-inspection:" + _digest([frappe.local.site, frappe.session.user, project_id, digest, probe_build()])
    report = frappe.cache.get_value(key, expires=True)
    if report is not None:
        return report
    if not allow_read:
        raise ExchangeError("preview_changed", 409)
    with project_lock(deadline):
        report = frappe.cache.get_value(key, expires=True)
        if report is not None:
            return report
        report = extract_native_mpp(source, deadline=deadline)
        if report.get("sourceSha256") != digest:
            raise ExchangeError("source_digest_mismatch", 422)
        status = report.get("status")
        if status in importer._EXTRACTED:
            reader = report.get("reader") or {}
            if reader.get("edition") != 2019 or reader.get("editionConfirmed") is not True:
                raise ExchangeError("desktop_extraction_failed", 422)
        if status in importer._EXTRACTED or status in _STABLE_REJECTIONS:
            frappe.cache.set_value(key, report, expires_in_sec=1800)
    return report


def _bind_external_by_default(report: dict, bindings: dict | None) -> dict:
    chosen = {} if bindings is None else dict(bindings)
    for row in report.get("recalculated", {}).get("model", {}).get("resources", []):
        if row["name"]:
            chosen.setdefault(str(row["uniqueId"]), {"kind": "external"})
    return chosen


def _replay(project_id: str, request_id: str, fingerprint: str) -> dict | None:
    existing = frappe.db.get_value(mpp._IMPORT, {"project": project_id, "owner": frappe.session.user, "request_id": request_id},
                                   mpp._IMPORT_RECEIPT_FIELDS, as_dict=True)
    if not existing:
        return None
    if json.loads(existing.review_json).get("fileRequestFingerprint") != fingerprint:
        raise ExchangeError("request_id_reused", 409)
    receipt = mpp._read_import_receipt(project_id, existing)
    if receipt is None:
        raise ExchangeError("forbidden", 403)
    return receipt


@frappe.whitelist(methods=["POST"])
def preview(project_id: str, source_name: str, source_base64: str, worker_bindings: dict | None = None,
            profile_id: str | None = None, accept_additional_baseline_loss: bool = False,
            accept_manual_summary_projection: bool = False) -> dict:
    try:
        deadline = native_deadline()
        source = _authorized_source(project_id, source_name, source_base64)
        report = _inspection(project_id, source, allow_read=True, deadline=deadline)
        if report.get("returnReference") or mpp_file_return.has_tasks(project_id):
            return mpp_file_return.preview(project_id, report, accept_manual_summary=accept_manual_summary_projection,
                                           accept_additional_baselines=accept_additional_baseline_loss)
        bindings = _bind_external_by_default(report, worker_bindings)
        return mpp.preview_import(project_id, source_name, source_base64, report, bindings, profile_id,
                                  compatibility_confirmed=True, schedule_projection=True,
                                  accept_additional_baseline_loss=accept_additional_baseline_loss,
                                  accept_manual_summary_projection=accept_manual_summary_projection)
    except LockError:
        return _error(ExchangeError("import_busy", 409))
    except ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def confirm(project_id: str, source_name: str, source_base64: str, preview_token: str, request_id: str,
            worker_bindings: dict | None = None, profile_id: str | None = None,
            accept_additional_baseline_loss: bool = False, accept_manual_summary_projection: bool = False) -> dict:
    try:
        source = _authorized_source(project_id, source_name, source_base64)
        request_id = _uuid(request_id)
        fingerprint = _digest([source_name, sha256(source).hexdigest(), preview_token, worker_bindings, profile_id,
                               accept_additional_baseline_loss, accept_manual_summary_projection])
        receipt = _replay(project_id, request_id, fingerprint)
        if receipt is not None:
            return receipt
        if mpp_file_return.has_tasks(project_id):
            return mpp_file_return.confirm(
                project_id, source_name, source, lambda: _inspection(project_id, source, allow_read=False),
                request_id, preview_token, accept_manual_summary=accept_manual_summary_projection,
                accept_additional_baselines=accept_additional_baseline_loss)
        report = _inspection(project_id, source, allow_read=False)
        if report.get("returnReference"):
            return mpp_file_return.confirm(
                project_id, source_name, source, lambda: report, request_id, preview_token,
                accept_manual_summary=accept_manual_summary_projection,
                accept_additional_baselines=accept_additional_baseline_loss)
        bindings = _bind_external_by_default(report, worker_bindings)
        return mpp.commit_import(project_id, source_name, source_base64, report, preview_token, request_id,
                                 bindings, profile_id, compatibility_confirmed=True, schedule_projection=True,
                                 accept_additional_baseline_loss=accept_additional_baseline_loss,
                                 accept_manual_summary_projection=accept_manual_summary_projection,
                                 file_request_fingerprint=fingerprint)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(ExchangeError("import_busy", 409))
    except (ExchangeError, frappe.PermissionError, frappe.ValidationError, frappe.DuplicateEntryError) as error:
        if isinstance(error, ExchangeError):
            return _error(error)
        frappe.clear_messages()
        status = 403 if isinstance(error, frappe.PermissionError) else 422
        return _error(ExchangeError("native_write_forbidden" if status == 403 else "native_write_rejected", status))
