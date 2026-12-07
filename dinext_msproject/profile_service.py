"""Site-specific drafts and immutable published profile versions."""

import json
import re
from dataclasses import asdict
from typing import TypedDict
from uuid import uuid4

import frappe

from dinext_msproject import profiles, rules
from dinext_msproject.exchange import ExchangeError, _digest, _identifier, _uuid
from dinext_msproject.frappe_profile_fields import catalog_code_fields, catalog_snapshot, sample_checks, task_fields
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.profile_document import save_profile_document

PROFILE = "MS Project Profile"
VERSION = "MS Project Profile Version"
ACTIVATION = "MS Project Profile Activation"
EDITOR = "MS Project Profile Editor"
PUBLISHER = "MS Project Profile Publisher"
_PROFILE_ID = re.compile(r"[a-z0-9][a-z0-9_-]{0,63}")


class PublishedProfile(TypedDict):
    profileId: str
    profileVersion: int
    templateVersion: int
    profileHash: str
    rulesVersion: str
    profile: dict
    catalogs: dict[str, rules.CatalogSnapshot]


class EffectiveProfileResponse(PublishedProfile):
    projectId: str


def authorize(*allowed: str) -> set[str]:
    roles = set(frappe.get_roles())
    if "System Manager" in roles:
        roles.update((EDITOR, PUBLISHER))
    if not roles.intersection(allowed):
        raise ExchangeError("forbidden", 403)
    return roles


def catalog() -> dict:
    roles = authorize(EDITOR, PUBLISHER)
    meta = frappe.get_meta("Task")
    fields = task_fields()
    linked = sorted({field.link_to for field in fields.values() if field.link_to})
    return {
        "templates": [{"id": purpose, "version": 1} for purpose in profiles.TEMPLATES],
        "fields": [{"name": name, "label": meta.get_label(name), **asdict(field)}
                   for name, field in fields.items()],
        "catalogSources": [{"doctype": doctype, "codeFields": code_fields}
                           for doctype in linked if (code_fields := catalog_code_fields(doctype))],
        "ruleOperators": [{"id": operator, "version": 1} for operator in rules.RULE_CATALOG],
        "columns": profiles.project_columns(),
        "canEdit": EDITOR in roles,
        "canPublish": PUBLISHER in roles,
    }


def _validate_id(profile_id: str) -> str:
    if not isinstance(profile_id, str) or not _PROFILE_ID.fullmatch(profile_id):
        raise ExchangeError("invalid_profile_id", 422)
    return profile_id


def _profile(profile_id: str, *, lock: bool = False):
    try:
        return frappe.get_doc(PROFILE, _validate_id(profile_id), for_update=lock)
    except frappe.DoesNotExistError as error:
        frappe.clear_last_message()
        raise ExchangeError("profile_missing", 404) from error


def _version(profile_id: str, number: int, *, lock: bool = False):
    if type(number) is not int or number < 1:
        raise ExchangeError("invalid_profile_version", 422)
    row = frappe.db.get_value(VERSION, f"{profile_id}-{number}", ["payload_json", "profile_hash"],
                              as_dict=True, for_update=lock)
    if row is None:
        raise ExchangeError("profile_version_missing", 404)
    return row


def _draft_state(row) -> dict:
    return {
        **json.loads(row.draft_json),
        "profileId": row.name,
        "draftRevision": row.draft_revision,
        "activeRevision": row.active_revision or None,
        "activeVersion": row.active_version or None,
    }


def list_profiles() -> list[dict]:
    authorize(EDITOR, PUBLISHER)
    return frappe.get_all(PROFILE, fields=["name as profileId", "label", "purpose", "active_version as activeVersion"],
                          order_by="label asc, name asc")


def get_profile(profile_id: str) -> dict:
    authorize(EDITOR, PUBLISHER)
    row = _profile(profile_id)
    history = frappe.get_all(ACTIVATION, filters={"profile_id": row.name}, fields=[
        "action", "version_number as profileVersion", "profile_hash as profileHash",
        "active_revision as activeRevision", "owner as actor", "creation as at",
    ], order_by="creation desc, name desc")
    return {**_draft_state(row), "history": history}


def export_draft(profile_id: str) -> dict:
    authorize(EDITOR, PUBLISHER)
    return json.loads(_profile(profile_id).draft_json)["profile"]


def _project_type_name(project_type: str | None) -> str | None:
    if project_type is None:
        return None
    _identifier(project_type, "invalid_project_type")
    name = frappe.db.get_value("Project Type", project_type, "name")
    if name is None or not frappe.has_permission(
        "Project Type", doc=name, ptype="read"
    ):
        raise ExchangeError("invalid_project_type", 422)
    return name


def save_draft(profile_id: str, draft: dict | str, expected_draft_revision: str | None) -> dict:
    authorize(EDITOR)
    _validate_id(profile_id)
    if isinstance(draft, str):
        try:
            draft = json.loads(draft)
        except (ValueError, RecursionError) as error:
            raise ExchangeError("invalid_draft", 422) from error
    fields = {"label", "projectType", "isDefault", "profile"}
    if not isinstance(draft, dict) or not fields <= draft.keys() or draft.keys() - (fields | {"catalogBindings"}):
        raise ExchangeError("invalid_draft", 422)
    if not profiles.valid_catalog_bindings(draft.get("catalogBindings", {})):
        raise ExchangeError("invalid_catalog_bindings", 422)
    _identifier(draft["label"], "invalid_label")
    draft = {**draft, "projectType": _project_type_name(draft["projectType"])}
    if type(draft["isDefault"]) is not bool:
        raise ExchangeError("invalid_default", 422)
    issues = profiles.draft_issues(draft["profile"])
    if issues:
        raise ExchangeError(issues[0]["code"], 422)
    purpose = draft["profile"]["template"]["id"]
    encoded = json.dumps(draft, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    revision = str(uuid4())
    if expected_draft_revision is None:
        row = frappe.get_doc({
            "doctype": PROFILE, "profile_id": profile_id, "purpose": purpose, "label": draft["label"],
            "draft_json": encoded, "draft_revision": revision, "default_key": _digest(["profile", profile_id]),
        })
        try:
            save_profile_document(row)
        except (frappe.DuplicateEntryError, frappe.UniqueValidationError) as error:
            frappe.clear_last_message()
            raise ExchangeError("draft_changed", 409) from error
    else:
        row = _profile(profile_id, lock=True)
        if row.draft_revision != _uuid(expected_draft_revision):
            raise ExchangeError("draft_changed", 409)
        if row.purpose != purpose:
            raise ExchangeError("purpose_changed", 422)
        if row.draft_json != encoded:
            row.update({"draft_json": encoded, "draft_revision": revision, "label": draft["label"]})
            save_profile_document(row)
    return _draft_state(row)


def _default_key(purpose: str, project_type: str | None) -> str:
    return _digest(["default", purpose, project_type])


def _effective(payload: dict, fields: dict[str, profiles.TaskField]) -> tuple[
    profiles.ProfilePreview, dict[str, rules.CatalogSnapshot]
]:
    profile = payload["profile"]
    bindings = payload.get("catalogBindings", {})
    report = profiles.preview(profile, fields.get, catalog_bindings=bindings)
    snapshots = {}
    if report["issues"]:
        return report, snapshots
    by_source = {}
    for alias, binding in profiles.used_catalog_bindings(profile, bindings).items():
        source = (binding["doctype"], binding["codeField"])
        try:
            if source not in by_source:
                by_source[source] = catalog_snapshot(binding)
            snapshots[alias] = by_source[source]
        except ExchangeError as error:
            report["issues"].append({"key": alias, "code": error.code})
            report["profileHash"] = None
    return report, snapshots


def _changes(old: dict, new: dict) -> list[dict]:
    return [{"key": key, "before": old.get(key), "after": new.get(key)}
            for key in sorted(old.keys() | new.keys()) if old.get(key) != new.get(key)]


def _scope(payload: dict) -> dict:
    return {"projectType": payload["projectType"], "isDefault": payload["isDefault"]}


def _sample(project_id: str | None, *, lock: bool) -> dict | None:
    if project_id is None:
        return None
    store = FrappeExchangeStore()
    store.authorize_project(project_id)
    count = len(store.visible_tasks(project_id))
    if lock:
        with store.write_scope(project_id):
            revision = store.revision(project_id)
    else:
        revision = store.revision(project_id)
    return {"projectId": project_id, "taskCount": count, "revision": revision}


def _review(row, payload: dict, sample_project_id: str | None, rollback_version: int | None, *, lock: bool) -> dict:
    _project_type_name(payload["projectType"])
    active = json.loads(_version(row.name, row.active_version, lock=lock).payload_json) if row.active_version else None
    fields = task_fields()
    profile = payload["profile"]
    report, snapshots = _effective(payload, fields)
    key = _default_key(row.purpose, payload["projectType"])
    if payload["isDefault"] and frappe.db.get_value(PROFILE, {"default_key": key}) not in (None, row.name):
        report["issues"].append({"key": "", "code": "default_exists"})
        report["profileHash"] = None
    sample = _sample(sample_project_id, lock=lock)
    if sample is not None and not report["issues"] and (snapshots or profile.get("rules")):
        sample["catalogAndRuleChecks"] = sample_checks(sample["projectId"], profile, fields, snapshots)
    active_revision = row.active_revision or None
    catalog_versions = {key: snapshot["version"] for key, snapshot in snapshots.items()}
    token = None
    if not report["issues"]:
        relevant_fields = {item["source"]["field"] for item in payload["profile"]["mappings"]}
        inputs = [
            row.name, row.draft_revision if rollback_version is None else rollback_version,
            active_revision, payload, sample, {name: asdict(fields[name]) for name in relevant_fields},
        ]
        if catalog_versions:
            inputs.append(catalog_versions)
        token = _digest(inputs)
    previous_profile = active["profile"] if active else {}
    previous_deletion = previous_profile.get("allowTaskDeletion") is True
    next_deletion = profile.get("allowTaskDeletion") is True
    previous_creation = previous_profile.get("allowTaskCreation") is True
    next_creation = profile.get("allowTaskCreation") is True
    previous_move = previous_profile.get("allowTaskMove") is True
    next_move = profile.get("allowTaskMove") is True
    previous_assignments = previous_profile.get("allowAssignments") is True
    next_assignments = profile.get("allowAssignments") is True
    previous_duration = previous_profile.get("allowDurationChanges") is True
    next_duration = profile.get("allowDurationChanges") is True
    return {
        **report, "previewToken": token, "activeRevision": active_revision, "activeVersion": row.active_version or None,
        "changes": _changes({item["key"]: item for item in previous_profile.get("mappings", [])},
                            {item["key"]: item for item in profile["mappings"]}),
        "ruleChanges": _changes({item["id"]: item for item in previous_profile.get("rules", [])},
                                {item["id"]: item for item in profile.get("rules", [])}),
        "catalogChanges": _changes((active or {}).get("catalogBindings", {}), payload.get("catalogBindings", {})),
        "taskDeletionChange": {"before": previous_deletion, "after": next_deletion}
        if previous_deletion != next_deletion else None,
        "taskCreationChange": {"before": previous_creation, "after": next_creation}
        if previous_creation != next_creation else None,
        "taskMoveChange": {"before": previous_move, "after": next_move}
        if previous_move != next_move else None,
        "assignmentChange": {"before": previous_assignments, "after": next_assignments}
        if previous_assignments != next_assignments else None,
        "durationChange": {"before": previous_duration, "after": next_duration}
        if previous_duration != next_duration else None,
        "catalogVersions": catalog_versions,
        "previousScope": _scope(active) if active else None, "scope": _scope(payload), "sample": sample,
    }


def preview(profile_id: str, sample_project_id: str | None, rollback_version: int | None) -> dict:
    authorize(EDITOR, PUBLISHER)
    row = _profile(profile_id)
    payload = json.loads(_version(profile_id, rollback_version).payload_json
                         if rollback_version is not None else row.draft_json)
    return _review(row, payload, sample_project_id, rollback_version, lock=False)


def _pin(profile_id: str, number: int, profile: dict, digest: str) -> dict:
    return {"profileId": profile_id, "profileVersion": number,
            "templateVersion": profile["template"]["version"], "profileHash": digest}


def activate(profile_id: str, request_id: str, preview_token: str, expected_active_revision: str | None,
             sample_project_id: str | None, rollback_version: int | None) -> dict:
    authorize(PUBLISHER)
    row = _profile(profile_id, lock=True)
    request_key = _digest([frappe.session.user, row.name, _uuid(request_id)])
    fingerprint = _digest([preview_token, expected_active_revision, sample_project_id, rollback_version])
    repeated = frappe.db.get_value(ACTIVATION, request_key, ["fingerprint", "response_json"],
                                   as_dict=True, for_update=True)
    if repeated:
        if repeated.fingerprint != fingerprint:
            raise ExchangeError("request_id_reused", 409)
        return json.loads(repeated.response_json)
    if (row.active_revision or None) != expected_active_revision:
        raise ExchangeError("active_profile_changed", 409)
    previous = _version(profile_id, rollback_version, lock=True) if rollback_version is not None else None
    if previous is not None and row.active_version == rollback_version:
        raise ExchangeError("profile_already_active", 409)
    payload = json.loads(previous.payload_json if previous is not None else row.draft_json)
    review = _review(row, payload, sample_project_id, rollback_version, lock=True)
    if not review["previewToken"] or review["previewToken"] != preview_token:
        issue = review["issues"][0]["code"] if review["issues"] else "preview_changed"
        raise ExchangeError(issue, 409)
    digest = review["profileHash"]
    number = rollback_version if previous is not None else (row.last_version or 0) + 1
    if previous is None:
        save_profile_document(frappe.get_doc({
            "doctype": VERSION, "version_key": f"{row.name}-{number}", "profile_id": row.name,
            "version_number": number, "profile_hash": digest, "payload_json": row.draft_json,
        }))
        row.last_version = number
    elif previous.profile_hash != digest:
        raise ExchangeError("profile_incompatible", 409)
    row.active_version = number
    row.active_revision = str(uuid4())
    row.default_key = (_default_key(row.purpose, payload["projectType"]) if payload["isDefault"]
                       else _digest(["profile", row.name]))
    try:
        save_profile_document(row)
    except frappe.UniqueValidationError as error:
        # A second profile may claim the same slot after the preview.
        frappe.clear_last_message()
        raise ExchangeError("default_exists", 409) from error
    result = {**_pin(row.name, number, payload["profile"], digest), "activeRevision": row.active_revision}
    save_profile_document(frappe.get_doc({
        "doctype": ACTIVATION, "request_key": request_key, "profile_id": row.name, "version_number": number,
        "action": "rollback" if previous else "publish", "profile_hash": digest, "active_revision": row.active_revision,
        "fingerprint": fingerprint, "response_json": json.dumps(result), "review_json": json.dumps(review),
    }))
    return result


def resolve(project_id: str, purpose: str, profile_id: str | None, *, lock: bool = False) -> EffectiveProfileResponse:
    project = FrappeExchangeStore().read_project(project_id)
    project_type = frappe.db.get_value("Project Type", project.project_type, "name") if project.project_type else None
    return {"projectId": project.name, **resolve_for_project_type(project_type, purpose, profile_id, lock=lock)}


def resolve_for_project_type(project_type: str | None, purpose: str, profile_id: str | None,
                             *, lock: bool = False) -> PublishedProfile:
    if purpose not in profiles.TEMPLATES:
        raise ExchangeError("unsupported_template", 422)
    filters = {"purpose": purpose, "active_version": [">", 0]}
    if profile_id is not None:
        filters["name"] = _validate_id(profile_id)
    else:
        filters["default_key"] = _default_key(purpose, project_type)
    selected = frappe.db.get_value(PROFILE, filters, ["name", "active_version"], as_dict=True, for_update=lock)
    if not selected and profile_id is None and project_type is not None:
        filters["default_key"] = _default_key(purpose, None)
        selected = frappe.db.get_value(PROFILE, filters, ["name", "active_version"], as_dict=True, for_update=lock)
    if not selected:
        raise ExchangeError("profile_not_available", 404)
    record = _version(selected.name, selected.active_version, lock=lock)
    payload = json.loads(record.payload_json)
    if payload["projectType"] not in (None, project_type):
        raise ExchangeError("profile_not_available", 404)
    profile = payload["profile"]
    report, snapshots = _effective(payload, task_fields())
    if report["profileHash"] != record.profile_hash:
        raise ExchangeError("profile_incompatible", 409)
    return {**_pin(selected.name, selected.active_version, profile, record.profile_hash),
            "profile": profile, "catalogs": snapshots,
            "rulesVersion": rules.rules_version(profile.get("rules", []))}
