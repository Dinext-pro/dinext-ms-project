"""Resolve the current Dinext schedule behind a verified internal MPP."""

import hmac
import json
import re
from typing import NamedTuple, TypedDict

import frappe
from werkzeug.wrappers import Response

from dinext_msproject.api import journal_oauth, mpp_export
from dinext_msproject.api.v1 import _error
from dinext_msproject.exchange import ExchangeError, _uuid
from dinext_msproject.frappe_schedule import current_schedule_revision_id, revision_schedule
from dinext_msproject.mpp_export import export_job_binding, open_export_value

_SHA256 = re.compile(r"[0-9a-f]{64}")
_RECEIPT_FIELDS = ("name", "actor", "project", "source_revision", "policy_json", "receipt_ciphertext",
                   "artifact_sha256", "artifact_content_sha256")


class _Issue(NamedTuple):
    project: str
    schedule_revision: str
    source_revision: str
    schedule_hash: str
    export_id: str
    artifact_sha256: str
    content_sha256: str | None


class WorkingMppSource(TypedDict):
    projectId: str
    scheduleRevisionId: str
    sourceRevision: str
    taskIds: list[str]
    resourceUids: list[int]
    artifactSha256: str
    contentSha256: str | None


@frappe.whitelist(methods=["GET"])
def resolve(artifact_sha256: str, release_id: str | None = None,
            content_sha256: str | None = None) -> WorkingMppSource | dict[str, str]:
    """Return task identities in their exported row order to the authorized issuer."""
    account = journal_oauth.account()
    if "code" in account:
        return account
    try:
        issue = _find_issue(account["userId"], artifact_sha256, content_sha256=content_sha256,
                            release_id=_uuid(release_id) if release_id is not None else None)
        schedule = _current_schedule(issue)
        positions = sorted(schedule["recalculated"]["positions"], key=lambda row: row["rowId"])
        task_ids = [schedule["taskIds"][str(row["taskUniqueId"])] for row in positions]
        resources = schedule["recalculated"]["model"]["resources"]
        return {"projectId": issue.project, "scheduleRevisionId": issue.schedule_revision,
                "sourceRevision": issue.source_revision, "taskIds": task_ids,
                "resourceUids": [row["uniqueId"] for row in resources], "artifactSha256": issue.artifact_sha256,
                "contentSha256": issue.content_sha256}
    except ExchangeError as error:
        return _error(error)


@frappe.whitelist(methods=["GET"])
def reference(artifact_sha256: str) -> Response | dict[str, str]:
    """Return the exact issued bytes to the same user for a native file comparison."""
    account = journal_oauth.account()
    if "code" in account:
        return account
    try:
        issue = _find_issue(account["userId"], artifact_sha256)
        _current_schedule(issue)
        return mpp_export._download_working_mpp_reference(issue.export_id)
    except ExchangeError as error:
        return _error(error)


def _current_schedule(issue: _Issue) -> dict:
    store = mpp_export._authorized_store(issue.project)
    if not store.read_project(issue.project).has_permission("write"):
        raise ExchangeError("forbidden", 403)
    if (store.revision(issue.project) != issue.source_revision
            or current_schedule_revision_id(issue.project, issue.source_revision) != issue.schedule_revision):
        raise ExchangeError("working_mpp_stale", 409)
    try:
        schedule = revision_schedule(issue.project, issue.schedule_revision, require_task_export=True)
    except ExchangeError as error:
        if error.code == "schedule_projection_changed":
            raise ExchangeError("working_mpp_stale", 409) from error
        raise
    if schedule["scheduleHash"] != issue.schedule_hash or schedule["sourceRevision"] != issue.source_revision:
        raise ExchangeError("working_mpp_stale", 409)
    return schedule


def _find_issue(actor: str, digest: str, *, content_sha256: str | None = None, release_id: str | None = None) -> _Issue:
    if not isinstance(digest, str) or not _SHA256.fullmatch(digest) or (
            content_sha256 is not None and (not isinstance(content_sha256, str) or not _SHA256.fullmatch(content_sha256))):
        raise ExchangeError("invalid_working_mpp_digest", 422)
    filters = {"actor": actor, "receipt_ciphertext": ["is", "set"]}
    lookup = [["artifact_sha256", "=", digest], ["artifact_sha256", "is", "not set"]]
    if content_sha256 is not None:
        lookup.append(["artifact_content_sha256", "=", content_sha256])
    # Earlier receipts can be located by their issued name if an Office open changed the bytes.
    candidates = frappe.get_all(mpp_export._EXPORT, filters=filters, fields=_RECEIPT_FIELDS,
                                or_filters=None if release_id else lookup)
    exact, content, named = [], [], []
    for row in candidates:
        issue = _match_issue(row, digest, content_sha256, release_id)
        if issue is None:
            continue
        if hmac.compare_digest(issue.artifact_sha256, digest):
            exact.append(issue)
        elif content_sha256 and issue.content_sha256 == content_sha256:
            content.append(issue)
        else:
            named.append(issue)
    matches = exact or content or named
    if not matches:
        raise ExchangeError("working_mpp_not_found", 404)
    if len({item[:4] for item in matches}) > 1:
        raise ExchangeError("working_mpp_ambiguous", 409)
    return matches[0]


def _match_issue(row, digest: str, content_sha256: str | None, release_id: str | None) -> _Issue | None:
    indexed = row.artifact_sha256 == digest or (content_sha256 is not None and row.artifact_content_sha256 == content_sha256)
    try:
        policy = json.loads(row.policy_json)
        if policy.get("purpose") != "internal-export" or not policy.get("verifierPin"):
            return None
        binding = export_job_binding(row.name, row.actor, row.project, row.source_revision, policy)
        evidence = json.loads(open_export_value(frappe.conf.get("encryption_key"), binding, "receipt", row.receipt_ciphertext))
        receipt = evidence["summary"]
        artifact_sha256 = receipt["artifactSha256"]
        stored_content = evidence.get("workingContentSha256")
        if not _SHA256.fullmatch(artifact_sha256):
            raise ExchangeError("export_artifact_corrupt", 409)
        if stored_content is not None and not _SHA256.fullmatch(stored_content):
            raise ExchangeError("export_artifact_corrupt", 409)
        if (not hmac.compare_digest(artifact_sha256, digest)
                and not (content_sha256 and stored_content == content_sha256)
                and not (release_id and receipt["revisionId"] == release_id)):
            return None
        revision_id = policy["scheduleRevisionId"]
        if (receipt["state"] != "ready" or receipt["scheduleRevisionId"] != revision_id
                or receipt["sourceRevision"] != row.source_revision or evidence["verification"]["kind"] != "schedule"):
            raise ExchangeError("export_artifact_corrupt", 409)
        return _Issue(row.project, revision_id, row.source_revision, policy["scheduleHash"], row.name,
                      artifact_sha256, stored_content)
    except ExchangeError as error:
        if indexed or error.code != "export_artifact_corrupt":
            raise
    except (AttributeError, KeyError, TypeError, ValueError) as error:
        if indexed:
            raise ExchangeError("export_artifact_corrupt", 409) from error
    return None
