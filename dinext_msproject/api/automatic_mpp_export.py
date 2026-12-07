"""Issue verified MPP files on behalf of the authenticated OAuth user."""

import base64
from time import monotonic, sleep

import frappe
from frappe.oauth import get_url_delimiter
from frappe.utils import get_datetime, now_datetime
from frappe.utils.background_jobs import get_job_status
from frappe.utils.file_manager import get_max_file_size
from rq.job import JobStatus
from werkzeug.wrappers import Response

from dinext_msproject.api import mpp_export
from dinext_msproject.api.v1 import _error
from dinext_msproject.exchange import ExchangeError
from dinext_msproject.mpp_project_2019 import render_native_mpp, require_probe

_SCOPE = "mpp-export"


@frappe.whitelist(methods=["GET"])
def oauth_config() -> dict:
    """Return the public parameters for the first-party Desk client."""
    try:
        require_probe()
        client_id = frappe.conf.get("ms_project_mpp_oauth_client")
        redirect_uri = client_id and frappe.db.get_value("OAuth Client", client_id, "default_redirect_uri")
        if not redirect_uri:
            raise ExchangeError("mpp_oauth_unconfigured", 409)
        return {"clientId": client_id, "redirectUri": redirect_uri, "scope": _SCOPE}
    except ExchangeError as error:
        return _error(error)


def _require_oauth() -> None:
    header = frappe.get_request_header("Authorization", "").split()
    client_id = frappe.conf.get("ms_project_mpp_oauth_client")
    if not client_id or len(header) != 2 or header[0].lower() != "bearer":
        raise ExchangeError("mpp_oauth_required", 401)
    token = frappe.db.get_value("OAuth Bearer Token", header[1],
                                ["user", "client", "status", "expiration_time", "scopes"], as_dict=True)
    if (not token or token.user == "Guest" or token.user != frappe.session.user or token.client != client_id
            or token.status != "Active" or not token.expiration_time or get_datetime(token.expiration_time) <= now_datetime()):
        raise ExchangeError("mpp_oauth_required", 401)
    scopes = set((token.scopes or "").split(get_url_delimiter()))
    active_scopes = set((frappe.db.get_value("OAuth Client", client_id, "scopes") or "").split(get_url_delimiter()))
    if _SCOPE not in scopes or not scopes <= active_scopes or not frappe.db.get_value("User", token.user, "enabled"):
        raise ExchangeError("mpp_oauth_required", 401)


def _purpose(purpose: str) -> mpp_export._ExportPurpose:
    if purpose not in ("internal-export", "contractor-export"):
        raise ExchangeError("invalid_export_purpose", 422)
    return purpose


def _queue_id(export_id: str) -> str:
    return f"ms-project-2019-{export_id}"


def _busy_key(export_id: str) -> str:
    return "msp:project-2019-busy:" + export_id


def _verification_state(export_id: str, *, report_busy: bool = False) -> str:
    if get_job_status(_queue_id(export_id)) in (JobStatus.QUEUED, JobStatus.STARTED):
        return "waiting_project" if report_busy and frappe.cache.get_value(_busy_key(export_id)) else "pending"
    # Use a current read after observing a terminal queue state. The previous transaction snapshot can predate the receipt.
    if frappe.db.get_value(mpp_export._EXPORT, export_id, "receipt_ciphertext", for_update=True):
        return "ready"
    return "waiting_project" if frappe.cache.get_value(_busy_key(export_id)) else "unavailable"


def _enqueue_unfinished(export_id: str, purpose: mpp_export._ExportPurpose, *, wait_for_project: bool = False) -> None:
    if not frappe.db.get_value(mpp_export._EXPORT, export_id, "receipt_ciphertext"):
        queue = frappe.conf.get("ms_project_2019_queue") or "long"
        frappe.enqueue(verify_job, queue=queue, timeout=240, job_id=_queue_id(export_id),
                       deduplicate=True, enqueue_after_commit=True, export_id=export_id, purpose=purpose,
                       wait_for_project=wait_for_project)


@frappe.whitelist(methods=["GET"])
def choices(project_id: str) -> Response | dict:
    try:
        _require_oauth()
        require_probe()
        return mpp_export._project_schedule_exports(project_id, automatic_state=_verification_state)
    except ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def start(project_id: str, request_id: str, purpose: str, schedule_revision_id: str | None = None,
          source_revision: str | None = None, profile_id: str | None = None, use_saved_revision: bool = False,
          confirmed_draft: bool = False, download_if_ready: bool = False) -> Response | mpp_export._ManagedScheduleExportJob | dict[str, str]:
    """Start verification or immediately deliver an already verified file."""
    try:
        _require_oauth()
        require_probe()
        purpose = _purpose(purpose)
        if type(download_if_ready) is not bool:
            raise ExchangeError("invalid_export_delivery", 422)
        contractor = purpose == "contractor-export"
        result = mpp_export._start_schedule_export(project_id, request_id, schedule_revision_id, source_revision, profile_id,
                                                  contractor=contractor, confirmed_draft=confirmed_draft,
                                                  protected_internal=not contractor,
                                                  use_saved_revision=use_saved_revision, automatic=True,
                                                  reuse_automatic=download_if_ready)
        if export_id := result.get("exportId"):
            if download_if_ready and frappe.db.get_value(mpp_export._EXPORT, export_id, "receipt_ciphertext"):
                return mpp_export._download_export(export_id, "mpp", purpose, enrollment=mpp_export._AUTOMATIC_VERIFIER)
            _enqueue_unfinished(export_id, purpose)
        return result
    except ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def retry(export_id: str, purpose: str) -> dict:
    try:
        _require_oauth()
        require_probe()
        purpose = _purpose(purpose)
        mpp_export._verified_job(export_id, mpp_export._AUTOMATIC_VERIFIER, purpose)
        _enqueue_unfinished(export_id, purpose)
        return {"exportId": export_id}
    except ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["GET"])
def status(export_id: str, purpose: str) -> dict:
    try:
        _require_oauth()
        mpp_export._verified_job(export_id, mpp_export._AUTOMATIC_VERIFIER, _purpose(purpose), lock=False)
        return {"state": _verification_state(export_id)}
    except ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["GET"])
def download(export_id: str, purpose: str, part: str = "mpp") -> Response | dict:
    try:
        _require_oauth()
        return mpp_export._download_export(export_id, part, _purpose(purpose), enrollment=mpp_export._AUTOMATIC_VERIFIER)
    except ExchangeError as error:
        return _error(error)


def _render_verified_job(export_id: str, manifest: str, *, contractor: bool, max_bytes: int, wait_for_project: bool):
    deadline = monotonic() + (50 if wait_for_project else 0)
    frappe.cache.delete_value(_busy_key(export_id))
    while True:
        try:
            verified = render_native_mpp(manifest, contractor=contractor, max_bytes=max_bytes)
        except ExchangeError as error:
            if error.code != "export_project_busy":
                frappe.cache.delete_value(_busy_key(export_id))
                raise
            frappe.cache.set_value(_busy_key(export_id), True, expires_in_sec=600)
            remaining = deadline - monotonic()
            if remaining <= 0:
                return None
            sleep(min(3, remaining))
        else:
            frappe.cache.delete_value(_busy_key(export_id))
            return verified


def verify_job(export_id: str, purpose: str, wait_for_project: bool = False) -> None:
    """Only the site worker can submit the result of its native verifier."""
    purpose = _purpose(purpose)
    verifier = mpp_export._AUTOMATIC_VERIFIER
    owner = frappe.session.user
    with frappe.cache.lock("dinext-msproject-2019", timeout=200, blocking_timeout=45 if wait_for_project else 90):
        job = mpp_export._verified_job(export_id, verifier, purpose, lock=False)
        if frappe.db.get_value(mpp_export._EXPORT, export_id, "receipt_ciphertext"):
            return
        manifest = job["manifest"]
        # Release the source transaction while Project creates and checks the file.
        frappe.db.commit()
        contractor = purpose == "contractor-export"
        max_bytes = min(get_max_file_size(), mpp_export._MAX_ARTIFACT_BYTES)
        rendered = _render_verified_job(export_id, manifest, contractor=contractor, max_bytes=max_bytes,
                                        wait_for_project=wait_for_project)
        if rendered is None:
            return
        report, artifact, public_key = rendered
        # The local writer reports the canonical digest separately from its signed document report.
        content_sha256 = report.pop("workingContentSha256", None)
        verify = mpp_export.verify_contractor_output if contractor else mpp_export.verify_schedule_output
        contents = verify(manifest, report, base64.b64encode(artifact).decode("ascii"), public_key=public_key, max_bytes=max_bytes)
        frappe.set_user(owner)
        try:
            job = mpp_export._verified_job(export_id, verifier, purpose)
            if job["manifest"] != manifest:
                raise ExchangeError("export_source_changed", 409)
            mpp_export._save_verified_output(export_id, job, purpose, report, contents, content_sha256=content_sha256)
            frappe.db.commit()
        except (frappe.QueryDeadlockError, frappe.QueryTimeoutError) as error:
            raise frappe.RetryBackgroundJobError from error
