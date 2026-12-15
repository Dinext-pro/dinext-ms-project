"""Issue verified MPP files on behalf of the authenticated OAuth user."""

import base64
from hashlib import sha256
from time import monotonic, sleep
from uuid import uuid4

import frappe
from frappe.oauth import get_url_delimiter
from frappe.utils import get_datetime, now_datetime
from frappe.utils.background_jobs import get_job_status
from frappe.utils.file_manager import get_max_file_size
from redis.exceptions import LockError
from rq.job import JobStatus
from werkzeug.wrappers import Response

from dinext_msproject import mpp_return_basis
from dinext_msproject.api import mpp_export
from dinext_msproject.api.v1 import _error
from dinext_msproject.exchange import ExchangeError, _digest
from dinext_msproject.frappe_export_projection import (
    current_schedule_without_matching_revision,
    current_task_positions,
    current_visible_schedule,
)
from dinext_msproject.frappe_schedule import current_schedule_revision_id
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.mpp_export import open_export_value, seal_export_value
from dinext_msproject.mpp_project_2019 import native_deadline, probe_build, project_lock, render_native_mpp, require_probe

_SCOPE = "mpp-export"
_LIMITED_SCOPE = {"export_scope_incomplete", "schedule_scope_incomplete", "schedule_worker_forbidden",
                  "assignment_not_accessible", "export_order_changed"}
_SNAPSHOT_CACHE_SECONDS = 900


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


@frappe.whitelist(methods=["POST"])
def download_current(project_id: str) -> Response | dict:
    """Return the verified current MPP in the request that asked for it."""
    try:
        deadline = native_deadline()
        _require_oauth()
        require_probe()
        use_projection = False
        for attempt in range(2):
            try:
                if use_projection:
                    return _download_snapshot(project_id, current_visible_schedule, deadline)
                return _download_current(project_id, deadline)
            except ExchangeError as error:
                if attempt or error.code not in _LIMITED_SCOPE | {
                    "stale_revision", "export_source_changed", "export_profile_changed", "schedule_projection_changed",
                }:
                    raise
                use_projection = error.code == "export_order_changed"
                frappe.db.rollback()
    except (LockError, frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(ExchangeError("export_busy", 409))
    except ExchangeError as error:
        frappe.db.rollback()
        return _error(error)


def _download_current(project_id: str, deadline: float) -> Response | dict:
    purpose = "internal-export"
    issue = mpp_export._start_schedule_export(project_id, str(uuid4()), None, None, None,
                                             protected_internal=True, automatic=True, reuse_automatic=True,
                                             current_download=True)
    if "code" in issue:
        if issue["code"] in _LIMITED_SCOPE:
            return _download_snapshot(project_id, current_visible_schedule, deadline)
        if issue["code"] == "no_current_schedule":
            return _download_snapshot(project_id, current_schedule_without_matching_revision, deadline)
        raise ExchangeError(issue["code"], frappe.local.response.get("http_status_code") or 409)
    export_id = issue["exportId"]
    job = _current_job(project_id, export_id, checked_schedule=issue.get("currentSchedule"))
    if frappe.db.get_value(mpp_export._EXPORT, export_id, "receipt_ciphertext", for_update=True):
        return mpp_export._download_verified_export(export_id, "mpp", purpose, job)
    manifest = job["manifest"]
    # Release database locks before waiting for another request or for Project.
    frappe.db.commit()
    with frappe.cache.lock("msp:current-export:" + export_id, timeout=120, blocking_timeout=8):
        max_bytes = min(get_max_file_size(), mpp_export._MAX_ARTIFACT_BYTES)
        receipt = frappe.db.get_value(mpp_export._EXPORT, export_id, "receipt_ciphertext")
        if not receipt:
            basis = None
            if job["policy"]["returnAllowed"]:
                scope = mpp_return_basis.scope_from_revision(project_id, job["policy"]["scheduleRevisionId"], lock=False)
                basis = mpp_return_basis.capture(project_id, scope)
            reference = uuid4().hex if basis else None
            frappe.db.commit()
            with project_lock(deadline):
                rendered = render_native_mpp(manifest, contractor=False, max_bytes=max_bytes, deadline=deadline,
                                             **({"return_reference": reference} if reference else {}))
            baseline = rendered[0].pop("returnBaseline", None)
            report, artifact, content_sha256 = _verified_output(manifest, rendered, purpose, max_bytes)
        _require_oauth()
        with mpp_export._read_as_issuer(frappe.session.user):
            job = _current_job(project_id, export_id)
            if job["manifest"] != manifest:
                raise ExchangeError("export_source_changed", 409)
            if not receipt:
                if reference:
                    mpp_return_basis.save(project_id, reference, basis, job["schedule"]["recalculated"], baseline,
                                          manual_summary=job["schedule"].get("manualSummaryProjection") is True)
                mpp_export._save_verified_output(export_id, job, purpose, report, artifact, content_sha256=content_sha256)
            response = mpp_export._download_verified_export(export_id, "mpp", purpose, job)
        frappe.db.commit()
        return response


def _download_snapshot(project_id: str, read_snapshot, deadline: float) -> Response:
    store = mpp_export._authorized_store(project_id)
    policy = mpp_export._schedule_export_policy(project_id, "internal-export", None)
    current = read_snapshot(project_id)
    cache_key = "msp:current-snapshot:" + _digest([frappe.local.site, frappe.session.user, project_id])
    build = probe_build()
    return_allowed = current.return_scope is not None and mpp_return_basis.accepts_return(store.read_project(project_id))
    binding = _digest([cache_key, current.fingerprint, current.accept_manual_summary, current.date_only,
                       policy, build, return_allowed])
    maximum = min(get_max_file_size(), mpp_export._MAX_ARTIFACT_BYTES)
    contents = _cached_snapshot(cache_key, binding, maximum)
    if contents is None:
        frappe.db.commit()
        with frappe.cache.lock(cache_key + ":render", timeout=120, blocking_timeout=8):
            contents = _cached_snapshot(cache_key, binding, maximum)
            if contents is None:
                basis = mpp_return_basis.capture(project_id, current.return_scope) if return_allowed else None
                reference = uuid4().hex if basis else None
                frappe.db.commit()
                manifest = mpp_export.schedule_manifest(str(uuid4()), current.snapshot,
                                                        accept_manual_summary_projection=current.accept_manual_summary,
                                                        date_only=current.date_only)
                with project_lock(deadline):
                    rendered = render_native_mpp(manifest, contractor=False, max_bytes=maximum, deadline=deadline,
                                                 **({"return_reference": reference} if reference else {}))
                baseline = rendered[0].pop("returnBaseline", None)
                report, contents, _ = _verified_output(manifest, rendered, "internal-export", maximum)
                cached = seal_export_value(frappe.conf.get("encryption_key"), binding, "artifact", contents)
                _check_snapshot_download(project_id, read_snapshot, current.fingerprint, policy, build, return_allowed)
                if reference:
                    mpp_return_basis.save(project_id, reference, basis, current.snapshot, baseline,
                                          manual_summary=current.accept_manual_summary)
                frappe.db.commit()
                frappe.cache.set_value(cache_key, (binding, report["artifactSha256"], cached),
                                       expires_in_sec=_SNAPSHOT_CACHE_SECONDS)
            else:
                _check_snapshot_download(project_id, read_snapshot, current.fingerprint, policy, build, return_allowed)
    return Response(contents, mimetype="application/octet-stream", headers={
        "Cache-Control": "private, no-store",
        "Content-Disposition": 'attachment; filename="schedule.mpp"',
        "X-Content-Type-Options": "nosniff",
    })


def _check_snapshot_download(project_id, read_snapshot, fingerprint, policy, build, return_allowed) -> None:
    _require_oauth()
    with mpp_export._read_as_issuer(frappe.session.user):
        store = mpp_export._authorized_store(project_id)
        if mpp_export._schedule_export_policy(project_id, "internal-export", None) != policy:
            raise ExchangeError("export_profile_changed", 409)
        current = read_snapshot(project_id)
        allowed = current.return_scope is not None and mpp_return_basis.accepts_return(store.read_project(project_id))
        if current.fingerprint != fingerprint or probe_build() != build or allowed != return_allowed:
            raise ExchangeError("export_source_changed", 409)


def _cached_snapshot(key: str, binding: str, maximum: int) -> bytes | None:
    cached = frappe.cache.get_value(key, expires=True)
    if not isinstance(cached, tuple) or len(cached) != 3 or cached[0] != binding:
        return None
    _, digest, ciphertext = cached
    try:
        artifact = open_export_value(frappe.conf.get("encryption_key"), binding, "artifact", ciphertext)
    except ExchangeError as error:
        if error.code != "export_artifact_corrupt":
            raise
        return None
    if 0 < len(artifact) <= maximum and sha256(artifact).hexdigest() == digest:
        return artifact
    return None


def _current_job(
    project_id: str, export_id: str, *, checked_schedule: dict | None = None,
) -> mpp_export._AuthorizedExportJob:
    store = FrappeExchangeStore()
    with store.write_scope(project_id):
        source_revision = store.revision(project_id)
        job = mpp_export._verified_job(export_id, mpp_export._AUTOMATIC_VERIFIER, "internal-export",
                                       current_only=True, checked_schedule=checked_schedule)
        project = store.read_project(project_id, for_update=True)
        if (job["sourceRevision"] != source_revision
                or job["policy"]["scheduleRevisionId"] != current_schedule_revision_id(project_id, source_revision, lock=True)
                or job["policy"].get("returnAllowed") != mpp_return_basis.accepts_return(project)):
            raise ExchangeError("export_source_changed", 409)
        schedule = job["schedule"]
        if schedule is None:
            raise ExchangeError("export_source_changed", 409)
        positions = schedule["recalculated"]["positions"]
        if current_task_positions(positions, schedule["taskIds"]) != sorted(positions, key=lambda row: row["rowId"]):
            raise ExchangeError("export_order_changed", 409)
        return job


def choices(project_id: str) -> Response | dict:
    try:
        _require_oauth()
        require_probe()
        return mpp_export._project_schedule_exports(project_id, automatic_state=_verification_state)
    except ExchangeError as error:
        return _error(error)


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


def status(export_id: str, purpose: str) -> dict:
    try:
        _require_oauth()
        mpp_export._verified_job(export_id, mpp_export._AUTOMATIC_VERIFIER, _purpose(purpose), lock=False)
        return {"state": _verification_state(export_id)}
    except ExchangeError as error:
        return _error(error)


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
        report, contents, content_sha256 = _verified_output(manifest, rendered, purpose, max_bytes)
        frappe.set_user(owner)
        try:
            job = mpp_export._verified_job(export_id, verifier, purpose)
            if job["manifest"] != manifest:
                raise ExchangeError("export_source_changed", 409)
            mpp_export._save_verified_output(export_id, job, purpose, report, contents, content_sha256=content_sha256)
            frappe.db.commit()
        except (frappe.QueryDeadlockError, frappe.QueryTimeoutError) as error:
            raise frappe.RetryBackgroundJobError from error


def _verified_output(manifest: str, rendered: tuple[dict, bytes, str], purpose: str, max_bytes: int):
    report, artifact, public_key = rendered
    # The writer reports the working-file digest separately from the signed report.
    content_sha256 = report.pop("workingContentSha256", None)
    verify = mpp_export.verify_contractor_output if purpose == "contractor-export" else mpp_export.verify_schedule_output
    contents = verify(manifest, report, base64.b64encode(artifact).decode("ascii"), public_key=public_key, max_bytes=max_bytes)
    return report, contents, content_sha256
