"""Freeze native MPP exports and deliver verified internal and contractor copies."""

import hashlib
import hmac
import json
import re
from collections.abc import Callable
from contextlib import contextmanager, nullcontext
from datetime import datetime, timezone
from typing import Literal, NotRequired, TypedDict
from uuid import uuid4

import frappe
from frappe.permissions import can_export
from frappe.utils.file_manager import get_max_file_size
from werkzeug.wrappers import Response

from dinext_msproject import exchange, mpp_return_basis, profile_service
from dinext_msproject.api import mpp
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_native_export import NativeExportScope, capture_native_schedule, check_native_export_scope
from dinext_msproject.frappe_schedule import SCHEDULE_REVISION, current_schedule_revision_id
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.mpp_export import (
    CONTRACTOR_PROJECTION_VERSION,
    ContractorVerification,
    NativeWriter,
    ScheduleVerification,
    contractor_identity_map,
    contractor_schedule_manifest,
    draft_manifest,
    export_job_binding,
    open_export_value,
    schedule_manifest,
    seal_export_value,
    verifier_key_hash,
    verify_contractor_output,
    verify_schedule_output,
)
from dinext_msproject.mpp_native_export import validate_working_week

_EXPORT = "MS Project Export Snapshot"
_CONTRACTOR_EXPORTER = "MS Project Contractor Exporter"
_CONTRACTOR_PURPOSE = "contractor-export"
_INTERNAL_PURPOSE = "internal-export"
_ExportPurpose = Literal["contractor-export", "internal-export"]
_DINEXT_SOURCE = "dinext-draft"
_EXPORT_ID = re.compile(r"[a-f0-9]{64}")
_JOB_FIELDS = ("actor", "project", "source_revision", "policy_json", "manifest_json")
_MAX_ARTIFACT_BYTES = 10 * 1024 * 1024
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


class _ExportInfo(TypedDict):
    sourceRevision: str
    policy: _ExportPolicy
    manifestSha256: str


class _ExportResult(_ExportInfo):
    manifest: str


class _ScheduleExportResult(_ExportResult):
    scheduleRevisionId: str


class _ContractorExportResult(_ScheduleExportResult):
    exportId: str


class _ManagedScheduleExportJob(_ExportInfo):
    exportId: str
    scheduleRevisionId: str
    currentSchedule: NotRequired[dict]


class _DinextContractorExportJob(_ExportInfo):
    exportId: str
    status: Literal["draft"]


class _VerifierEnrollment(TypedDict):
    user: str | None
    publicKey: str | None
    pin: str


_AUTOMATIC_VERIFIER: _VerifierEnrollment = {"user": None, "publicKey": None, "pin": "automatic-project-2019"}


class _WorkerManifest(TypedDict):
    exportId: str
    manifest: str
    manifestSha256: str


class _AuthorizedExportJob(TypedDict):
    binding: str
    manifest: str
    policy: dict
    sourceRevision: str
    schedule: dict | None
    scope: NativeExportScope | None


class _ContractorReceiptProfile(TypedDict):
    purpose: Literal["contractor-export"]
    profileVersion: int
    templateVersion: int
    profileHash: str
    rulesVersion: str


class _InternalReceiptProfile(_ExportPolicy):
    purpose: Literal["internal-export"]


class _DinextSourceReceipt(TypedDict):
    origin: Literal["dinext"]
    revision: str
    calendarSha256: str


class _OptionalReceiptSource(TypedDict, total=False):
    source: _DinextSourceReceipt


class _NativeReceipt(TypedDict):
    schemaVersion: Literal[1]
    state: Literal["ready"]
    revisionId: str
    verifiedAt: str
    manifestSha256: str
    artifactSha256: str
    nativeFormat: str
    writer: NativeWriter
    composition: dict[str, int]


class _ContractorReceipt(_NativeReceipt, _OptionalReceiptSource):
    status: Literal["draft"]
    profile: _ContractorReceiptProfile
    omittedFields: list[str]
    warnings: list[str]


class _InternalReceipt(_NativeReceipt):
    scheduleRevisionId: str
    sourceRevision: str
    profile: _InternalReceiptProfile
    omittedFields: list[str]
    warnings: list[str]


class _InternalExportCompletion(TypedDict):
    exportId: str
    state: Literal["ready"]
    artifactSha256: str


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
        profile = profile_service.resolve(project_id, _INTERNAL_PURPOSE, profile_id, lock=True)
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
def start_internal_schedule_export(
    project_id: str, request_id: str, schedule_revision_id: str, source_revision: str, profile_id: str | None = None,
    use_saved_revision: bool = False,
) -> _ManagedScheduleExportJob | dict[str, str]:
    """Freeze an internal schedule for delivery by the enrolled Project verifier."""
    return _start_schedule_export(project_id, request_id, schedule_revision_id, source_revision, profile_id,
                                  protected_internal=True, use_saved_revision=use_saved_revision)


@frappe.whitelist(methods=["POST"])
def start_contractor_schedule_export(
    project_id: str, request_id: str, schedule_revision_id: str, source_revision: str,
    confirmed_draft: bool = False, profile_id: str | None = None, require_verified: bool = False,
    use_saved_revision: bool = False,
) -> _ContractorExportResult | _ManagedScheduleExportJob | dict[str, str]:
    """Freeze a sanitized contractor copy after acknowledging the export request."""
    if type(require_verified) is not bool:
        return _error(exchange.ExchangeError("invalid_export_verification", 422))
    return _start_schedule_export(project_id, request_id, schedule_revision_id, source_revision, profile_id,
                                  contractor=True, confirmed_draft=confirmed_draft, require_verified=require_verified,
                                  use_saved_revision=use_saved_revision)


@frappe.whitelist(methods=["GET"])
def project_schedule_exports(project_id: str) -> Response:
    """Expose export choices and the caller's recent protected verification requests."""
    return _project_schedule_exports(project_id)


def _project_schedule_exports(project_id: str, *, automatic_state: Callable[[str], str] | None = None) -> Response:
    status = 200
    try:
        store = FrappeExchangeStore()
        project_id = store.read_project(project_id).name
        enrollments = {}
        for purpose in (_INTERNAL_PURPOSE, _CONTRACTOR_PURPOSE):
            try:
                _require_export_permission(store.actor, purpose)
                enrollment = _AUTOMATIC_VERIFIER if automatic_state else _require_verifier_enrollment(purpose)
                _require_independent_verifier(store.actor, enrollment)
                enrollments[purpose] = enrollment
            except exchange.ExchangeError:
                continue

        revision = None
        purposes = []
        saved_revisions = []
        if enrollments and frappe.db.exists(SCHEDULE_REVISION, {"project": project_id}):
            source_revision = store.revision(project_id)
            candidate = current_schedule_revision_id(project_id, source_revision)
            if candidate is not None:
                purposes = _revision_export_purposes(project_id, candidate, enrollments)
                if purposes:
                    revision = {"id": candidate, "sourceRevision": source_revision,
                                "createdAt": frappe.db.get_value(SCHEDULE_REVISION, candidate, "creation")}
            saved_revisions = _saved_export_choices(project_id, enrollments, revision["id"] if revision else None)

        result = {"revision": revision, "purposes": purposes,
                  "recentJobs": _recent_protected_exports(project_id, store.actor, enrollments, automatic_state)}
        if saved_revisions:
            result["savedRevisions"] = saved_revisions
    except exchange.ExchangeError as error:
        status, result = error.status, {"code": error.code}
    return Response(frappe.as_json({"message": result}), status=status, mimetype="application/json",
                    headers={"Cache-Control": "private, no-store"})


def _revision_export_purposes(project_id: str, revision_id: str, enrollments: dict[_ExportPurpose, _VerifierEnrollment],
                              *, explicit_saved_revision: bool = False) -> list[_ExportPurpose]:
    purposes = []
    for purpose in enrollments:
        try:
            mpp.revision_schedule(project_id, revision_id, require_task_export=purpose == _INTERNAL_PURPOSE,
                                  explicit_saved_revision=explicit_saved_revision)
        except exchange.ExchangeError:
            continue
        purposes.append(purpose)
    return purposes


def _saved_export_choices(project_id: str, enrollments: dict[_ExportPurpose, _VerifierEnrollment],
                          current_id: str | None) -> list[dict]:
    filters = {"project": project_id}
    if current_id is not None:
        filters["name"] = ["!=", current_id]
    # The schedule documents are private. Expose metadata only after the source checks for each purpose.
    rows = frappe.get_all(SCHEDULE_REVISION, filters=filters, fields=["name", "source_revision", "creation"],
                          order_by="creation desc, name desc", limit_page_length=20)
    choices = []
    for row in rows:
        purposes = _revision_export_purposes(project_id, row.name, enrollments, explicit_saved_revision=True)
        if purposes:
            choices.append({"id": row.name, "sourceRevision": row.source_revision,
                            "createdAt": row.creation, "purposes": purposes})
    return choices


def _recent_protected_exports(project_id: str, actor: str, enrollments: dict[_ExportPurpose, _VerifierEnrollment],
                              automatic_state: Callable[[str], str] | None = None) -> list[dict]:
    if not enrollments:
        return []
    rows = frappe.get_all(_EXPORT, filters={"project": project_id, "actor": actor},
                          fields=["name", "creation", "policy_json", "receipt_ciphertext"],
                          order_by="creation desc, name desc", limit_page_length=20)
    result = []
    for row in rows:
        policy = json.loads(row.policy_json)
        purpose = policy.get("purpose")
        if purpose not in enrollments or not policy.get("verifierPin"):
            continue
        if (policy["verifierPin"] == _AUTOMATIC_VERIFIER["pin"]) != (automatic_state is not None):
            continue
        job = {"exportId": row.name, "purpose": purpose, "createdAt": row.creation,
               "state": "ready" if row.receipt_ciphertext else "pending"}
        if automatic_state:
            job["scheduleRevisionId"] = policy["scheduleRevisionId"]
            if not row.receipt_ciphertext:
                job["state"] = automatic_state(row.name)
                if job["state"] == "unavailable":
                    job["code"] = "export_verification_failed"
        try:
            _verified_job(row.name, enrollments[purpose], purpose, lock=False)
        except exchange.ExchangeError as error:
            job.update(state="unavailable", code=error.code)
        result.append(job)
    return result


@frappe.whitelist(methods=["POST"])
def start_dinext_contractor_schedule_export(
    project_id: str, request_id: str, working_week: list, confirmed_draft: bool = False, profile_id: str | None = None,
) -> _DinextContractorExportJob | dict[str, str]:
    """Freeze a protected contractor draft from native tasks and an explicit working week."""
    savepoint = "dinext_msp_native_schedule_export"
    frappe.db.savepoint(savepoint)
    try:
        store = FrappeExchangeStore()
        _require_contractor_export(store.actor)
        project_id = store.read_project(project_id).name
        if confirmed_draft is not True:
            raise exchange.ExchangeError("draft_confirmation_required", 422)
        enrollment = _require_verifier_enrollment(_CONTRACTOR_PURPOSE)
        request_id = exchange._uuid(request_id)
        working_week = validate_working_week(working_week)
        policy = _schedule_export_policy(project_id, _CONTRACTOR_PURPOSE, profile_id)
        export_id = _request_key(store, project_id, request_id)
        intent = exchange._digest([working_week, policy["profileId"]])
        # Resolving the pin locks the profile before any export-row lock, as in finish/download.
        # A locking read sees a concurrent start committed while this call waited for the profile.
        previous = frappe.db.get_value(_EXPORT, export_id, _JOB_FIELDS, as_dict=True, for_update=True)
        if previous:
            manifest = _replay_dinext_export(export_id, previous, project_id, enrollment, policy, working_week, intent)
            revision = previous.source_revision
        else:
            snapshot, scope, revision, _ = capture_native_schedule(store, project_id, working_week)
            inputs = {**policy, "purpose": _CONTRACTOR_PURPOSE, "contractorProjectionVersion": CONTRACTOR_PROJECTION_VERSION,
                      "sourceKind": _DINEXT_SOURCE, "scheduleHash": revision, "intentHash": intent,
                      "verifierPin": enrollment["pin"]}
            manifest = _freeze(store, project_id, request_id, revision, inputs,
                               lambda edition: contractor_schedule_manifest(edition, snapshot), scope=scope)
        return {"exportId": export_id, "sourceRevision": revision, "policy": policy,
                "manifestSha256": hashlib.sha256(manifest.encode()).hexdigest(), "status": "draft"}
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError, frappe.DuplicateEntryError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("export_busy", 409))
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


def _replay_dinext_export(export_id: str, previous, project_id: str, enrollment: _VerifierEnrollment,
                         policy: _ExportPolicy, working_week: list, intent: str) -> str:
    saved = json.loads(previous.policy_json)
    old_intent = saved.get("intentHash")
    if (previous.project != project_id or previous.actor != frappe.session.user
            or saved.get("sourceKind") != _DINEXT_SOURCE or old_intent not in (None, intent)
            or any(saved.get(key) != policy[key] for key in _POLICY_FIELDS)):
        raise exchange.ExchangeError("request_id_reused", 409)
    manifest = _verified_job(export_id, enrollment, _CONTRACTOR_PURPOSE, existing=previous)["manifest"]
    if old_intent is None:
        # Earlier native jobs already recorded the explicit week in their authenticated manifest.
        days = json.loads(manifest)["snapshot"]["model"]["weekdays"]
        week = {row["day"]: [[row[f"start{index}"], row[f"finish{index}"]] for index in (1, 2)
                             if row[f"start{index}"] is not None] for row in days}
        if [week[day] for day in (2, 3, 4, 5, 6, 7, 1)] != working_week:
            raise exchange.ExchangeError("request_id_reused", 409)
    return manifest


def _start_schedule_export(
    project_id: str, request_id: str, schedule_revision_id: str | None, source_revision: str | None, profile_id: str | None,
    *, contractor: bool = False, confirmed_draft: bool = False, protected_internal: bool = False,
    require_verified: bool = False, use_saved_revision: bool = False, automatic: bool = False, reuse_automatic: bool = False,
    current_download: bool = False,
) -> _ScheduleExportResult | _ContractorExportResult | _ManagedScheduleExportJob | dict[str, str]:
    if type(use_saved_revision) is not bool:
        return _error(exchange.ExchangeError("invalid_revision_selection", 422))
    savepoint = "dinext_msp_schedule_export"
    frappe.db.savepoint(savepoint)
    try:
        enrollment = _AUTOMATIC_VERIFIER if automatic else None
        purpose = _CONTRACTOR_PURPOSE if contractor else _INTERNAL_PURPOSE
        if contractor:
            store = FrappeExchangeStore()
            _require_contractor_export(store.actor)
            store.read_project(project_id)
            if confirmed_draft is not True:
                raise exchange.ExchangeError("draft_confirmation_required", 422)
            if not automatic:
                enrollment = (_require_verifier_enrollment(purpose) if require_verified or use_saved_revision
                              else _verifier_enrollment(purpose))
        else:
            store = _authorized_store(project_id)
            if protected_internal and not automatic:
                enrollment = _require_verifier_enrollment(purpose)
                _require_independent_verifier(store.actor, enrollment)
        request_id = exchange._uuid(request_id)
        if reuse_automatic and not use_saved_revision and schedule_revision_id is None and source_revision is None:
            source_revision = store.revision(project_id)
            schedule_revision_id = current_schedule_revision_id(project_id, source_revision)
            if schedule_revision_id is None:
                raise exchange.ExchangeError("no_current_schedule", 409)
        schedule_revision_id = exchange._uuid(schedule_revision_id)
        policy = _schedule_export_policy(project_id, purpose, profile_id)
        export_id = _request_key(store, project_id, request_id)
        if enrollment is not None:
            replay = _replay_protected_schedule_export(export_id, project_id, source_revision, schedule_revision_id, policy,
                                                        enrollment, purpose, use_saved_revision=use_saved_revision)
            if replay is not None:
                return replay
        with store.write_scope(project_id):
            if not use_saved_revision and store.revision(project_id) != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            schedule = mpp.revision_schedule(project_id, schedule_revision_id, lock=True, require_task_export=not contractor,
                                             explicit_saved_revision=use_saved_revision)
            if schedule["sourceRevision"] != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            inputs = {**policy, "scheduleRevisionId": schedule_revision_id, "scheduleHash": schedule["scheduleHash"]}
            if current_download:
                inputs["currentDownloadPolicy"] = 4
                inputs["returnAllowed"] = mpp_return_basis.accepts_return(store.read_project(project_id, for_update=True))
            if use_saved_revision:
                inputs["useSavedRevision"] = True
            if contractor:
                inputs.update(purpose=purpose, contractorProjectionVersion=CONTRACTOR_PROJECTION_VERSION)
            if enrollment is not None:
                inputs.update(purpose=purpose, verifierPin=enrollment["pin"])
            if protected_internal:
                import_revision_id = schedule.get("importScheduleRevisionId", schedule_revision_id)
                inputs["sourceWarnings"] = mpp.schedule_source_warnings(project_id, import_revision_id, schedule["sourceSha256"])
            if reuse_automatic:
                existing = _reusable_automatic_export(store.actor, project_id, source_revision, inputs)
                if existing is not None:
                    existing_id, manifest = existing
                    result = _managed_schedule_result(existing_id, source_revision, schedule_revision_id, policy, manifest)
                    if current_download:
                        result["currentSchedule"] = schedule
                    return result
            build_manifest = contractor_schedule_manifest if contractor else schedule_manifest
            manifest = _freeze(store, project_id, request_id, source_revision, inputs,
                               lambda edition: build_manifest(
                                   edition, schedule["recalculated"],
                                   accept_manual_summary_projection=schedule.get("manualSummaryProjection") is True))
        if enrollment is not None:
            result = _managed_schedule_result(export_id, source_revision, schedule_revision_id, policy, manifest)
            if current_download:
                result["currentSchedule"] = schedule
            return result
        result = {**_result(source_revision, policy, manifest), "scheduleRevisionId": schedule_revision_id}
        if contractor:
            result["exportId"] = export_id
        return result
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError, frappe.DuplicateEntryError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("export_busy", 409))
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


def _reusable_automatic_export(actor: str, project_id: str, source_revision: str, policy: dict) -> tuple[str, str] | None:
    filters = {"actor": actor, "project": project_id, "source_revision": source_revision, "policy_json": json.dumps(policy)}
    # Prefer a completed file if earlier versions created multiple requests for the same selection.
    for completed in ("set", "not set"):
        candidate = frappe.db.get_value(_EXPORT, {**filters, "receipt_ciphertext": ["is", completed]},
                                        ["name", "policy_json", "manifest_json"], as_dict=True,
                                        order_by="creation desc", for_update=True)
        if candidate and json.loads(candidate.policy_json) == policy:
            binding = export_job_binding(candidate.name, actor, project_id, source_revision, policy)
            manifest, _ = _open_job_source(binding, candidate.manifest_json, False)
            return candidate.name, manifest
    return None


def _replay_protected_schedule_export(export_id: str, project_id: str, source_revision: str, schedule_revision_id: str,
                                      current: _ExportPolicy, enrollment: _VerifierEnrollment,
                                      purpose: _ExportPurpose, *, use_saved_revision: bool) -> _ManagedScheduleExportJob | None:
    # Recheck the export row under lock after the schedule and file, as in a new freeze.
    previous = frappe.db.get_value(_EXPORT, export_id, _JOB_FIELDS, as_dict=True)
    if previous is None:
        return None
    saved = json.loads(previous.policy_json)
    if (previous.actor != frappe.session.user or previous.project != project_id or previous.source_revision != source_revision
            or saved.get("purpose") != purpose or saved.get("profileId") != current["profileId"]
            or saved.get("scheduleRevisionId") != schedule_revision_id
            or saved.get("useSavedRevision", False) != use_saved_revision):
        raise exchange.ExchangeError("request_id_reused", 409)
    job = _verified_job(export_id, enrollment, purpose, existing=previous)
    policy = {key: saved[key] for key in _POLICY_FIELDS}
    return _managed_schedule_result(export_id, source_revision, schedule_revision_id, policy, job["manifest"])


def _managed_schedule_result(export_id: str, source_revision: str, schedule_revision_id: str,
                             policy: _ExportPolicy, manifest: str) -> _ManagedScheduleExportJob:
    return {
        "exportId": export_id, "scheduleRevisionId": schedule_revision_id, "sourceRevision": source_revision,
        "policy": policy, "manifestSha256": hashlib.sha256(manifest.encode("utf-8")).hexdigest(),
    }


def _schedule_export_policy(project_id: str, purpose: str, profile_id: str | None) -> _ExportPolicy:
    version = profile_service.resolve(project_id, purpose, profile_id, lock=True)
    profile = version["profile"]
    if (profile["mappings"] or profile.get("rules")
            or (purpose == _CONTRACTOR_PURPOSE and profile["template"] != {"id": purpose, "version": 1})):
        raise exchange.ExchangeError("unsupported_schedule_profile", 422)
    return {key: version[key] for key in _POLICY_FIELDS}


@frappe.whitelist(methods=["POST"])
def load_contractor_export_manifest(export_id: str) -> _WorkerManifest | dict[str, str]:
    """Give an enrolled verifier the projection for one managed export."""
    return _load_export_manifest(export_id, _CONTRACTOR_PURPOSE)


@frappe.whitelist(methods=["POST"])
def load_internal_export_manifest(export_id: str) -> _WorkerManifest | dict[str, str]:
    """Give the enrolled internal verifier the frozen schedule."""
    return _load_export_manifest(export_id, _INTERNAL_PURPOSE)


def _load_export_manifest(export_id: str, purpose: _ExportPurpose) -> _WorkerManifest | dict[str, str]:
    try:
        enrollment = _require_verifier_enrollment(purpose)
        job = _verified_job(export_id, enrollment, purpose, by_verifier=True)
        manifest = job["manifest"]
        return {"exportId": export_id, "manifest": manifest, "manifestSha256": hashlib.sha256(manifest.encode()).hexdigest()}
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("export_busy", 409))
    except exchange.ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["POST"])
def finish_contractor_export(export_id: str, artifact_base64: str,
                             report: "ContractorVerification") -> _ContractorReceipt | dict[str, str]:
    """Store the artifact once its native writer attestation has been checked."""
    return _finish_export(export_id, artifact_base64, report, _CONTRACTOR_PURPOSE)


@frappe.whitelist(methods=["POST"])
def finish_internal_export(export_id: str, artifact_base64: str,
                           report: "ScheduleVerification") -> _InternalExportCompletion | dict[str, str]:
    """Store the internal artifact after verifying its native writer attestation."""
    result = _finish_export(export_id, artifact_base64, report, _INTERNAL_PURPOSE)
    if "code" in result:
        return result
    return {"exportId": export_id, "state": result["state"], "artifactSha256": result["artifactSha256"]}


def _finish_export(export_id: str, artifact_base64: str, report: ContractorVerification | ScheduleVerification,
                   purpose: _ExportPurpose) -> _ContractorReceipt | _InternalReceipt | dict[str, str]:
    savepoint = "dinext_msp_finish_export"
    frappe.db.savepoint(savepoint)
    try:
        enrollment = _require_verifier_enrollment(purpose)
        job = _verified_job(export_id, enrollment, purpose, by_verifier=True)
        manifest = job["manifest"]
        contractor = purpose == _CONTRACTOR_PURPOSE
        verify = verify_contractor_output if contractor else verify_schedule_output
        artifact = verify(manifest, report, artifact_base64, public_key=enrollment["publicKey"],
                          max_bytes=min(get_max_file_size(), _MAX_ARTIFACT_BYTES))
        return _save_verified_output(export_id, job, purpose, report, artifact)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("export_busy", 409))
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


def _save_verified_output(export_id, job, purpose, report, artifact, *, content_sha256=None):
    binding, manifest, schedule = job["binding"], job["manifest"], job["schedule"]
    encryption_key = frappe.conf.get("encryption_key")
    previous = frappe.db.get_value(_EXPORT, export_id, "receipt_ciphertext", for_update=True)
    if previous:
        receipt = json.loads(open_export_value(encryption_key, binding, "receipt", previous))["summary"]
        if receipt["artifactSha256"] != report["artifactSha256"]:
            raise exchange.ExchangeError("export_already_finalized", 409)
        return receipt
    contractor = purpose == _CONTRACTOR_PURPOSE
    receipt = (_contractor_receipt(manifest, job["policy"], report) if contractor
               else _internal_receipt(manifest, job["policy"], report, job["sourceRevision"]))
    evidence = {"summary": receipt, "verification": report}
    if not contractor and content_sha256 is not None:
        evidence["workingContentSha256"] = content_sha256
    if schedule is not None:
        evidence["sourceSha256"] = schedule["sourceSha256"]
        if contractor:
            evidence["aliases"] = contractor_identity_map(schedule["recalculated"])
    else:
        evidence["sourceScope"] = job["scope"]
    saved = {
        "receipt_ciphertext": seal_export_value(encryption_key, binding, "receipt", json.dumps(evidence).encode("utf-8")),
        "artifact_ciphertext": seal_export_value(encryption_key, binding, "artifact", artifact),
    }
    if not contractor:
        saved["artifact_sha256"] = receipt["artifactSha256"]
        if content_sha256 is not None:
            saved["artifact_content_sha256"] = content_sha256
    frappe.db.set_value(_EXPORT, export_id, saved)
    return receipt


@frappe.whitelist(methods=["GET"])
def download_contractor_export(export_id: str, part: str = "mpp") -> Response | dict[str, str]:
    return _download_export(export_id, part, _CONTRACTOR_PURPOSE)


@frappe.whitelist(methods=["GET"])
def download_internal_export(export_id: str, part: str = "mpp") -> Response | dict[str, str]:
    return _download_export(export_id, part, _INTERNAL_PURPOSE)


def _download_working_mpp_reference(export_id: str) -> Response | dict[str, str]:
    row = frappe.db.get_value(_EXPORT, {"name": export_id, "actor": frappe.session.user}, "policy_json")
    if not row:
        raise exchange.ExchangeError("export_not_found", 404)
    policy = json.loads(row)
    enrollment = _AUTOMATIC_VERIFIER if policy.get("verifierPin") == _AUTOMATIC_VERIFIER["pin"] else None
    return _download_export(export_id, "mpp", _INTERNAL_PURPOSE, enrollment=enrollment)


def _download_export(export_id: str, part: str, purpose: _ExportPurpose, *, enrollment=None) -> Response | dict[str, str]:
    """Download an owned result after rechecking its current scope and profile."""
    try:
        if part not in ("mpp", "report"):
            raise exchange.ExchangeError("invalid_export_part", 422)
        job = _verified_job(export_id, enrollment or _require_verifier_enrollment(purpose), purpose)
        return _download_verified_export(export_id, part, purpose, job)
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("export_busy", 409))
    except exchange.ExchangeError as error:
        return _error(error)


def _download_verified_export(
    export_id: str, part: str, purpose: _ExportPurpose, job: _AuthorizedExportJob,
) -> Response:
    fields = ["receipt_ciphertext"] + (["artifact_ciphertext"] if part == "mpp" else [])
    result = frappe.db.get_value(_EXPORT, export_id, fields, as_dict=True, for_update=True)
    if not result or not result.receipt_ciphertext:
        raise exchange.ExchangeError("export_not_ready", 409)
    encryption_key = frappe.conf.get("encryption_key")
    receipt = json.loads(open_export_value(encryption_key, job["binding"], "receipt", result.receipt_ciphertext))["summary"]
    label = "contractor-schedule-draft" if purpose == _CONTRACTOR_PURPOSE else "internal-schedule"
    stem = f"{label}-{receipt['revisionId']}"
    if part == "report":
        content, filename, media_type = json.dumps(receipt), f"{stem}.json", "application/json"
    else:
        filename, media_type = f"{stem}.mpp", "application/octet-stream"
        content = open_export_value(encryption_key, job["binding"], "artifact", result.artifact_ciphertext)
        if not hmac.compare_digest(hashlib.sha256(content).hexdigest(), receipt["artifactSha256"]):
            raise exchange.ExchangeError("export_artifact_corrupt", 409)
    return Response(content, mimetype=media_type, headers={
        "Cache-Control": "private, no-store",
        "Content-Disposition": f'attachment; filename="{filename}"',
        "X-Content-Type-Options": "nosniff",
    })


def _verifier_enrollment(purpose: _ExportPurpose) -> _VerifierEnrollment | None:
    prefix = "ms_project_contractor_verifier" if purpose == _CONTRACTOR_PURPOSE else "ms_project_internal_verifier"
    configured_user = frappe.conf.get(f"{prefix}_user")
    public_key = frappe.conf.get(f"{prefix}_public_key")
    if configured_user is None and public_key is None:
        return None
    if not exchange._valid_line(configured_user) or not public_key:
        raise exchange.ExchangeError("export_verifier_unconfigured", 409)
    user = frappe.db.get_value("User", {"name": configured_user, "enabled": 1}, "name")
    if not user or user in ("Administrator", "Guest") or _contractor_role_assigned(user) or "System Manager" in frappe.get_roles(user):
        raise exchange.ExchangeError("export_verifier_unconfigured", 409)
    return {"user": user, "publicKey": public_key, "pin": exchange._digest([user, verifier_key_hash(public_key)])}


def _require_verifier_enrollment(purpose: _ExportPurpose) -> _VerifierEnrollment:
    enrollment = _verifier_enrollment(purpose)
    if enrollment is None:
        raise exchange.ExchangeError("export_verifier_unconfigured", 409)
    return enrollment


def _require_independent_verifier(issuer: str, enrollment: _VerifierEnrollment) -> None:
    if issuer == enrollment["user"]:
        raise exchange.ExchangeError("export_verifier_unconfigured", 409)


def _verified_job(export_id: str, enrollment: _VerifierEnrollment, purpose: _ExportPurpose, *, by_verifier: bool = False,
                  existing=None, lock: bool = True, current_only: bool = False,
                  checked_schedule: dict | None = None) -> _AuthorizedExportJob:
    actor = frappe.session.user
    if by_verifier:
        if actor != enrollment["user"]:
            raise exchange.ExchangeError("forbidden", 403)
    else:
        _require_export_permission(actor, purpose)
    if not isinstance(export_id, str) or not _EXPORT_ID.fullmatch(export_id):
        raise exchange.ExchangeError("export_not_found", 404)
    filters = {"name": export_id} if by_verifier else {"name": export_id, "actor": actor}
    job = existing if existing is not None else frappe.db.get_value(_EXPORT, filters, _JOB_FIELDS, as_dict=True)
    if not job:
        raise exchange.ExchangeError("export_not_found", 404)
    policy = json.loads(job.policy_json)
    if policy.get("purpose") != purpose or not policy.get("verifierPin"):
        raise exchange.ExchangeError("export_not_found", 404)
    if policy["verifierPin"] != enrollment["pin"]:
        raise exchange.ExchangeError("export_verifier_changed", 409)
    _require_independent_verifier(job.actor, enrollment)
    binding = export_job_binding(export_id, job.actor, job.project, job.source_revision, policy)
    manifest, scope = _open_job_source(binding, job.manifest_json, policy.get("sourceKind") == _DINEXT_SOURCE)
    with _read_as_issuer(job.actor) if by_verifier else nullcontext():
        schedule = _check_current_export_access(job, policy, scope, purpose, lock=lock,
                                                current_only=current_only, checked_schedule=checked_schedule)
    if lock and frappe.db.get_value(_EXPORT, filters, _JOB_FIELDS, as_dict=True, for_update=True) != job:
        raise exchange.ExchangeError("export_source_changed", 409)
    return {"binding": binding, "manifest": manifest, "policy": policy, "sourceRevision": job.source_revision,
            "schedule": schedule, "scope": scope}


@contextmanager
def _read_as_issuer(issuer: str):
    # Permission hooks consult the current user even when called by a worker.
    # Keep the authenticated worker session and isolate request-local permission caches.
    previous = (frappe.session.user, frappe.local.cache, frappe.local.role_permissions, frappe.local.user_perms)
    frappe.session.user, frappe.local.cache, frappe.local.role_permissions, frappe.local.user_perms = issuer, {}, {}, None
    try:
        yield
    finally:
        frappe.session.user, frappe.local.cache, frappe.local.role_permissions, frappe.local.user_perms = previous


def _check_current_export_access(job, policy: dict, scope: NativeExportScope | None, purpose: _ExportPurpose,
                                 *, lock: bool, current_only: bool = False,
                                 checked_schedule: dict | None = None) -> dict | None:
    _require_export_permission(job.actor, purpose)
    if not frappe.db.get_value("User", job.actor, "enabled"):
        raise exchange.ExchangeError("forbidden", 403)
    try:
        current = profile_service.resolve(job.project, purpose, policy["profileId"], lock=lock)
    except exchange.ExchangeError as error:
        if error.code not in ("profile_not_available", "profile_incompatible"):
            raise
        raise exchange.ExchangeError("export_profile_changed", 409) from error
    contractor = purpose == _CONTRACTOR_PURPOSE
    if ((contractor and policy.get("contractorProjectionVersion") != CONTRACTOR_PROJECTION_VERSION)
            or any(current[key] != policy[key] for key in ("profileHash", "templateVersion", "rulesVersion"))):
        raise exchange.ExchangeError("export_profile_changed", 409)
    if scope is not None:
        check_native_export_scope(job.project, scope, lock=lock)
        return None
    # The direct download may already have checked the complete current schedule
    # while selecting this job in the same transaction.
    schedule = checked_schedule
    if schedule is None:
        schedule = mpp.revision_schedule(job.project, policy["scheduleRevisionId"], lock=lock,
                                         require_task_export=not contractor, frozen_export=not current_only,
                                         explicit_saved_revision=policy.get("useSavedRevision") is True)
    if schedule["scheduleHash"] != policy["scheduleHash"] or schedule["sourceRevision"] != job.source_revision:
        raise exchange.ExchangeError("export_source_changed", 409)
    return schedule


def _native_receipt(model: dict, report: ContractorVerification | ScheduleVerification) -> _NativeReceipt:
    return {
        "schemaVersion": 1, "state": "ready", "revisionId": report["revisionId"],
        "verifiedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "manifestSha256": report["manifestSha256"], "artifactSha256": report["artifactSha256"],
        "nativeFormat": report["nativeFormat"], "writer": report["writer"],
        "composition": {key: len(model[key]) for key in ("tasks", "dependencies", "resources", "assignments", "exceptions")},
    }


def _contractor_receipt(manifest: str, policy: dict, report: ContractorVerification) -> _ContractorReceipt:
    snapshot = json.loads(manifest)["snapshot"]
    model = snapshot["model"]
    receipt: _ContractorReceipt = {
        **_native_receipt(model, report),
        "status": "draft",
        "profile": {"purpose": _CONTRACTOR_PURPOSE, **{key: policy[key] for key in _POLICY_FIELDS if key != "profileId"}},
        "omittedFields": ["attachments", "contacts", "costs", "externalLinks", "internalIdentifiers", "notes", "rates"],
        "warnings": ["schedule_labels_replaced"],
    }
    if policy.get("sourceKind") == _DINEXT_SOURCE or policy.get("verifierPin") == _AUTOMATIC_VERIFIER["pin"]:
        receipt["source"] = {"origin": "dinext", "revision": policy["scheduleHash"],
                             "calendarSha256": exchange._digest(
                                 [snapshot["projectCalendar"], model["weekdays"], model["exceptions"]])}
    return receipt


def _internal_receipt(manifest: str, policy: dict, report: ScheduleVerification, source_revision: str) -> _InternalReceipt:
    return {
        **_native_receipt(json.loads(manifest)["snapshot"]["model"], report),
        "scheduleRevisionId": policy["scheduleRevisionId"],
        "sourceRevision": source_revision,
        "profile": {"purpose": _INTERNAL_PURPOSE, **{key: policy[key] for key in _POLICY_FIELDS}},
        "omittedFields": ["additionalBaselines", "documentMetadataOutsideSchedule"],
        "warnings": policy.get("sourceWarnings", []),
    }


def _require_export_permission(actor: str, purpose: _ExportPurpose) -> None:
    if purpose == _CONTRACTOR_PURPOSE:
        _require_contractor_export(actor)
    else:
        _require_task_export()


def _require_contractor_export(actor: str) -> None:
    # Frappe reports every role for Administrator. External issue requires a
    # persisted assignment, and a role revocation must also block frozen retries.
    if not frappe.db.exists("Role", {"name": _CONTRACTOR_EXPORTER, "disabled": 0}) or not _contractor_role_assigned(actor):
        raise exchange.ExchangeError("forbidden", 403)


def _contractor_role_assigned(actor: str) -> bool:
    return bool(frappe.db.exists(
        "Has Role", {"parenttype": "User", "parentfield": "roles", "parent": actor, "role": _CONTRACTOR_EXPORTER},
    ))


def _authorized_store(project_id: str) -> FrappeExchangeStore:
    store = FrappeExchangeStore()
    store.read_project(project_id)
    _require_task_export()
    return store


def _require_task_export() -> None:
    if not frappe.has_permission("Task", "export") and not can_export("Task", is_owner=True):
        raise exchange.ExchangeError("forbidden", 403)


def _freeze(store, project_id, request_id, source_revision, inputs, make_manifest, *, scope: NativeExportScope | None = None):
    request_key = _request_key(store, project_id, request_id)
    managed = "verifierPin" in inputs
    binding = export_job_binding(request_key, store.actor, project_id, source_revision, inputs) if managed else None
    previous = frappe.db.get_value(_EXPORT, request_key, ["source_revision", "policy_json", "manifest_json"],
                                   as_dict=True, for_update=True)
    if previous is not None:
        if previous.source_revision != source_revision or json.loads(previous.policy_json) != inputs:
            raise exchange.ExchangeError("request_id_reused", 409)
        return _open_job_source(binding, previous.manifest_json, scope is not None)[0] if binding else previous.manifest_json
    manifest = make_manifest(str(uuid4()))
    payload = json.dumps({"manifest": manifest, "scope": scope}) if scope is not None else manifest
    stored = seal_export_value(frappe.conf.get("encryption_key"), binding, "manifest", payload.encode("utf-8")) if binding else payload
    frappe.get_doc({
        "doctype": _EXPORT, "request_key": request_key, "project": project_id,
        "actor": store.actor, "source_revision": source_revision, "policy_json": json.dumps(inputs),
        "manifest_json": stored,
    }).insert(ignore_permissions=True)
    return manifest


def _open_job_source(binding: str, stored: str, native: bool) -> tuple[str, NativeExportScope | None]:
    payload = open_export_value(frappe.conf.get("encryption_key"), binding, "manifest", stored).decode("utf-8")
    if not native:
        return payload, None
    try:
        source = json.loads(payload)
        scope = source["scope"]
        if not isinstance(source["manifest"], str) or not isinstance(scope, dict) or set(scope) != NativeExportScope.__required_keys__:
            raise ValueError("Invalid native source envelope")
        return source["manifest"], scope
    except (ValueError, KeyError, TypeError) as error:
        raise exchange.ExchangeError("export_artifact_corrupt", 409) from error


def _request_key(store, project_id, request_id) -> str:
    return exchange._digest([frappe.local.site, store.actor, project_id, request_id])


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
