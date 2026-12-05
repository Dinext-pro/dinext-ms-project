"""Freeze native MPP exports and deliver verified contractor copies."""

import hashlib
import hmac
import json
import re
from contextlib import contextmanager, nullcontext
from datetime import datetime, timezone
from typing import Literal, TypedDict
from uuid import uuid4

import frappe
from frappe.permissions import can_export
from frappe.utils.file_manager import get_max_file_size
from werkzeug.wrappers import Response

from dinext_msproject import exchange, profile_service
from dinext_msproject.api import mpp
from dinext_msproject.api.v1 import _error
from dinext_msproject.frappe_native_export import NativeExportScope, capture_native_schedule, check_native_export_scope
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.mpp_export import (
    CONTRACTOR_PROJECTION_VERSION,
    ContractorVerification,
    ContractorWriter,
    contractor_identity_map,
    contractor_schedule_manifest,
    contractor_verifier_key_hash,
    draft_manifest,
    export_job_binding,
    open_export_value,
    schedule_manifest,
    seal_export_value,
    verify_contractor_output,
)
from dinext_msproject.mpp_native_export import validate_working_week

_EXPORT = "MS Project Export Snapshot"
_CONTRACTOR_EXPORTER = "MS Project Contractor Exporter"
_CONTRACTOR_PURPOSE = "contractor-export"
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


class _ContractorExportJob(_ExportInfo):
    exportId: str
    scheduleRevisionId: str


class _DinextContractorExportJob(_ExportInfo):
    exportId: str
    status: Literal["draft"]


class _VerifierEnrollment(TypedDict):
    user: str
    publicKey: str
    pin: str


class _ContractorWorkerManifest(TypedDict):
    exportId: str
    manifest: str
    manifestSha256: str


class _AuthorizedContractorJob(TypedDict):
    binding: str
    manifest: str
    policy: dict
    schedule: dict | None
    scope: NativeExportScope | None


class _ContractorReceiptProfile(TypedDict):
    purpose: Literal["contractor-export"]
    profileVersion: int
    templateVersion: int
    profileHash: str
    rulesVersion: str


class _DinextSourceReceipt(TypedDict):
    origin: Literal["dinext"]
    revision: str
    calendarSha256: str


class _OptionalReceiptSource(TypedDict, total=False):
    source: _DinextSourceReceipt


class _ContractorReceipt(_OptionalReceiptSource):
    schemaVersion: Literal[1]
    state: Literal["ready"]
    status: Literal["draft"]
    revisionId: str
    verifiedAt: str
    manifestSha256: str
    artifactSha256: str
    nativeFormat: str
    writer: ContractorWriter
    profile: _ContractorReceiptProfile
    composition: dict[str, int]
    omittedFields: list[str]
    warnings: list[str]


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
) -> _ContractorExportResult | _ContractorExportJob | dict[str, str]:
    """Freeze a sanitized contractor copy of a confirmed draft schedule revision."""
    return _start_schedule_export(project_id, request_id, schedule_revision_id, source_revision, profile_id,
                                  contractor=True, confirmed_draft=confirmed_draft)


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
        enrollment = _require_verifier_enrollment()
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
            snapshot, scope, revision = capture_native_schedule(store, project_id, working_week)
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
    manifest = _contractor_job(export_id, enrollment, existing=previous)["manifest"]
    if old_intent is None:
        # Earlier native jobs already recorded the explicit week in their authenticated manifest.
        days = json.loads(manifest)["snapshot"]["model"]["weekdays"]
        week = {row["day"]: [[row[f"start{index}"], row[f"finish{index}"]] for index in (1, 2)
                             if row[f"start{index}"] is not None] for row in days}
        if [week[day] for day in (2, 3, 4, 5, 6, 7, 1)] != working_week:
            raise exchange.ExchangeError("request_id_reused", 409)
    return manifest


def _start_schedule_export(
    project_id: str, request_id: str, schedule_revision_id: str, source_revision: str, profile_id: str | None,
    *, contractor: bool = False, confirmed_draft: bool = False,
) -> _ScheduleExportResult | _ContractorExportResult | _ContractorExportJob | dict[str, str]:
    savepoint = "dinext_msp_schedule_export"
    frappe.db.savepoint(savepoint)
    try:
        enrollment = None
        if contractor:
            store = FrappeExchangeStore()
            _require_contractor_export(store.actor)
            store.read_project(project_id)
            if confirmed_draft is not True:
                raise exchange.ExchangeError("draft_confirmation_required", 422)
            enrollment = _verifier_enrollment()
        else:
            store = _authorized_store(project_id)
        request_id = exchange._uuid(request_id)
        schedule_revision_id = exchange._uuid(schedule_revision_id)
        purpose = _CONTRACTOR_PURPOSE if contractor else "internal-export"
        policy = _schedule_export_policy(project_id, purpose, profile_id)
        with store.write_scope(project_id):
            if store.revision(project_id) != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            schedule = mpp.revision_schedule(project_id, schedule_revision_id, lock=True, require_task_export=not contractor)
            if schedule["sourceRevision"] != source_revision:
                raise exchange.ExchangeError("stale_revision", 409)
            inputs = {**policy, "scheduleRevisionId": schedule_revision_id, "scheduleHash": schedule["scheduleHash"]}
            if contractor:
                inputs.update(purpose=purpose, contractorProjectionVersion=CONTRACTOR_PROJECTION_VERSION)
                if enrollment is not None:
                    inputs["verifierPin"] = enrollment["pin"]
            build_manifest = contractor_schedule_manifest if contractor else schedule_manifest
            manifest = _freeze(store, project_id, request_id, source_revision, inputs,
                               lambda edition: build_manifest(edition, schedule["recalculated"]))
        result = {**_result(source_revision, policy, manifest), "scheduleRevisionId": schedule_revision_id}
        if contractor:
            result["exportId"] = _request_key(store, project_id, request_id)
            if enrollment is not None:
                del result["manifest"]
        return result
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


def _schedule_export_policy(project_id: str, purpose: str, profile_id: str | None) -> _ExportPolicy:
    version = profile_service.resolve(project_id, purpose, profile_id, lock=True)
    profile = version["profile"]
    if (profile["mappings"] or profile.get("rules")
            or (purpose == _CONTRACTOR_PURPOSE and profile["template"] != {"id": purpose, "version": 1})):
        raise exchange.ExchangeError("unsupported_schedule_profile", 422)
    return {key: version[key] for key in _POLICY_FIELDS}


@frappe.whitelist(methods=["POST"])
def load_contractor_export_manifest(export_id: str) -> _ContractorWorkerManifest | dict[str, str]:
    """Give an enrolled verifier the projection for one managed export."""
    try:
        enrollment = _require_verifier_enrollment()
        job = _contractor_job(export_id, enrollment, by_verifier=True)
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
    savepoint = "dinext_msp_finish_contractor_export"
    frappe.db.savepoint(savepoint)
    try:
        enrollment = _require_verifier_enrollment()
        job = _contractor_job(export_id, enrollment, by_verifier=True)
        manifest, binding, schedule = job["manifest"], job["binding"], job["schedule"]
        artifact = verify_contractor_output(manifest, report, artifact_base64, public_key=enrollment["publicKey"],
                                           max_bytes=min(get_max_file_size(), _MAX_ARTIFACT_BYTES))
        encryption_key = frappe.conf.get("encryption_key")
        previous = frappe.db.get_value(_EXPORT, export_id, "receipt_ciphertext", for_update=True)
        if previous:
            receipt = json.loads(open_export_value(encryption_key, binding, "receipt", previous))["summary"]
            if receipt["artifactSha256"] != report["artifactSha256"]:
                raise exchange.ExchangeError("export_already_finalized", 409)
            return receipt
        receipt = _contractor_receipt(manifest, job["policy"], report)
        evidence = {"summary": receipt, "verification": report}
        if schedule is not None:
            evidence.update(sourceSha256=schedule["sourceSha256"], aliases=contractor_identity_map(schedule["recalculated"]))
        else:
            evidence["sourceScope"] = job["scope"]
        # Frappe Document/DocShare access must never reveal plaintext artifacts or receipts.
        frappe.db.set_value(_EXPORT, export_id, {
            "receipt_ciphertext": seal_export_value(encryption_key, binding, "receipt", json.dumps(evidence).encode("utf-8")),
            "artifact_ciphertext": seal_export_value(encryption_key, binding, "artifact", artifact),
        })
        return receipt
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("export_busy", 409))
    except exchange.ExchangeError as error:
        frappe.db.rollback(save_point=savepoint)
        return _error(error)


@frappe.whitelist(methods=["GET"])
def download_contractor_export(export_id: str, part: str = "mpp") -> Response | dict[str, str]:
    """Download an owned result after rechecking its current scope and profile."""
    try:
        if part not in ("mpp", "report"):
            raise exchange.ExchangeError("invalid_export_part", 422)
        job = _contractor_job(export_id, _require_verifier_enrollment())
        fields = ["receipt_ciphertext"] + (["artifact_ciphertext"] if part == "mpp" else [])
        result = frappe.db.get_value(_EXPORT, export_id, fields, as_dict=True, for_update=True)
        if not result or not result.receipt_ciphertext:
            raise exchange.ExchangeError("export_not_ready", 409)
        encryption_key = frappe.conf.get("encryption_key")
        receipt = json.loads(open_export_value(encryption_key, job["binding"], "receipt", result.receipt_ciphertext))["summary"]
        stem = f"contractor-schedule-draft-{receipt['revisionId']}"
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
    except (frappe.QueryDeadlockError, frappe.QueryTimeoutError):
        frappe.db.rollback()
        return _error(exchange.ExchangeError("export_busy", 409))
    except exchange.ExchangeError as error:
        return _error(error)


def _verifier_enrollment() -> _VerifierEnrollment | None:
    configured_user = frappe.conf.get("ms_project_contractor_verifier_user")
    public_key = frappe.conf.get("ms_project_contractor_verifier_public_key")
    if configured_user is None and public_key is None:
        return None
    if not exchange._valid_line(configured_user) or not public_key:
        raise exchange.ExchangeError("export_verifier_unconfigured", 409)
    user = frappe.db.get_value("User", {"name": configured_user, "enabled": 1}, "name")
    if not user or user in ("Administrator", "Guest") or _contractor_role_assigned(user) or "System Manager" in frappe.get_roles(user):
        raise exchange.ExchangeError("export_verifier_unconfigured", 409)
    return {"user": user, "publicKey": public_key, "pin": exchange._digest([user, contractor_verifier_key_hash(public_key)])}


def _require_verifier_enrollment() -> _VerifierEnrollment:
    enrollment = _verifier_enrollment()
    if enrollment is None:
        raise exchange.ExchangeError("export_verifier_unconfigured", 409)
    return enrollment


def _contractor_job(export_id: str, enrollment: _VerifierEnrollment, *, by_verifier: bool = False,
                    existing=None) -> _AuthorizedContractorJob:
    actor = frappe.session.user
    if by_verifier:
        if actor != enrollment["user"]:
            raise exchange.ExchangeError("forbidden", 403)
    else:
        _require_contractor_export(actor)
    if not isinstance(export_id, str) or not _EXPORT_ID.fullmatch(export_id):
        raise exchange.ExchangeError("export_not_found", 404)
    filters = {"name": export_id} if by_verifier else {"name": export_id, "actor": actor}
    job = existing if existing is not None else frappe.db.get_value(_EXPORT, filters, _JOB_FIELDS, as_dict=True)
    if not job:
        raise exchange.ExchangeError("export_not_found", 404)
    policy = json.loads(job.policy_json)
    if policy.get("purpose") != _CONTRACTOR_PURPOSE or not policy.get("verifierPin"):
        raise exchange.ExchangeError("export_not_found", 404)
    if policy["verifierPin"] != enrollment["pin"]:
        raise exchange.ExchangeError("export_verifier_changed", 409)
    binding = export_job_binding(export_id, job.actor, job.project, job.source_revision, policy)
    manifest, scope = _open_job_source(binding, job.manifest_json, policy.get("sourceKind") == _DINEXT_SOURCE)
    with _read_as_issuer(job.actor) if by_verifier else nullcontext():
        schedule = _check_current_export_access(job, policy, scope)
    if frappe.db.get_value(_EXPORT, filters, _JOB_FIELDS, as_dict=True, for_update=True) != job:
        raise exchange.ExchangeError("export_source_changed", 409)
    return {"binding": binding, "manifest": manifest, "policy": policy, "schedule": schedule, "scope": scope}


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


def _check_current_export_access(job, policy: dict, scope: NativeExportScope | None) -> dict | None:
    _require_contractor_export(job.actor)
    if not frappe.db.get_value("User", job.actor, "enabled"):
        raise exchange.ExchangeError("forbidden", 403)
    try:
        current = profile_service.resolve(job.project, _CONTRACTOR_PURPOSE, policy["profileId"], lock=True)
    except exchange.ExchangeError as error:
        if error.code not in ("profile_not_available", "profile_incompatible"):
            raise
        raise exchange.ExchangeError("export_profile_changed", 409) from error
    if (policy.get("contractorProjectionVersion") != CONTRACTOR_PROJECTION_VERSION
            or any(current[key] != policy[key] for key in ("profileHash", "templateVersion", "rulesVersion"))):
        raise exchange.ExchangeError("export_profile_changed", 409)
    if scope is not None:
        check_native_export_scope(job.project, scope)
        return None
    schedule = mpp.revision_schedule(job.project, policy["scheduleRevisionId"], lock=True, frozen_export=True)
    if schedule["scheduleHash"] != policy["scheduleHash"] or schedule["sourceRevision"] != job.source_revision:
        raise exchange.ExchangeError("export_source_changed", 409)
    return schedule


def _contractor_receipt(manifest: str, policy: dict, report: ContractorVerification) -> _ContractorReceipt:
    snapshot = json.loads(manifest)["snapshot"]
    model = snapshot["model"]
    receipt: _ContractorReceipt = {
        "schemaVersion": 1, "state": "ready", "status": "draft", "revisionId": report["revisionId"],
        "verifiedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "manifestSha256": report["manifestSha256"], "artifactSha256": report["artifactSha256"],
        "nativeFormat": report["nativeFormat"], "writer": report["writer"],
        "profile": {"purpose": _CONTRACTOR_PURPOSE, **{key: policy[key] for key in _POLICY_FIELDS if key != "profileId"}},
        "composition": {key: len(model[key]) for key in ("tasks", "dependencies", "resources", "assignments", "exceptions")},
        "omittedFields": ["attachments", "contacts", "costs", "externalLinks", "internalIdentifiers", "notes", "rates"],
        "warnings": ["schedule_labels_replaced"],
    }
    if policy.get("sourceKind") == _DINEXT_SOURCE:
        receipt["source"] = {"origin": "dinext", "revision": policy["scheduleHash"],
                             "calendarSha256": exchange._digest(
                                 [snapshot["projectCalendar"], model["weekdays"], model["exceptions"]])}
    return receipt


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
    if not frappe.has_permission("Task", "export") and not can_export("Task", is_owner=True):
        raise exchange.ExchangeError("forbidden", 403)
    return store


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
