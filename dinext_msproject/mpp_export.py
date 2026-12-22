"""Manifests accepted by the native MPP writers and proofs of verified output."""

import base64
import binascii
import json
import re
from collections import defaultdict
from hashlib import sha256
from typing import Literal, TypedDict
from uuid import UUID, uuid5

from cryptography.exceptions import InvalidSignature, UnsupportedAlgorithm
from cryptography.fernet import Fernet, InvalidToken
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import padding, rsa

from dinext_msproject import mpp_import, mpp_schedule
from dinext_msproject.exchange import ExchangeError, _digest, _uuid, _valid_line

CONTRACTOR_PROJECTION_VERSION = 1
_NATIVE_FORMAT = "MSProject.MPP.14"
_DESKTOP_VERSION = re.compile(r"[0-9]{1,6}(?:\.[0-9]{1,6}){1,3}")
_ExportComponent = Literal["artifact", "manifest", "receipt"]


class NativeWriter(TypedDict):
    edition: Literal[2019]
    version: str
    build: str
    architecture: Literal["x86", "x64", "arm64"]
    editionConfirmed: Literal[True]


class _VerificationFields(TypedDict):
    schemaVersion: Literal[1]
    revisionId: str
    manifestSha256: str
    artifactSha256: str
    writer: NativeWriter
    passed: Literal[True]
    verifiedReadOnly: Literal[True]
    nativeFormat: Literal["MSProject.MPP.14"]
    signature: str


class ContractorVerification(_VerificationFields):
    kind: Literal["contractor-schedule"]
    contractorFieldsVerified: Literal[True]


class ScheduleVerification(_VerificationFields):
    kind: Literal["schedule"]
    contractorFieldsVerified: Literal[False]


def export_job_binding(export_id: str, issuer: str, project: str, source_revision: str, policy: dict) -> str:
    return _digest([export_id, issuer, project, source_revision, policy])


def seal_export_value(key: str | None, binding: str, component: _ExportComponent, value: bytes) -> str:
    scope = f"Dinext MS Project export/{binding}/{component}\n".encode("ascii")
    return _export_cipher(key).encrypt(scope + value).decode("ascii")


def open_export_value(key: str | None, binding: str, component: _ExportComponent, token: str) -> bytes:
    scope = f"Dinext MS Project export/{binding}/{component}\n".encode("ascii")
    if not isinstance(token, str):
        raise ExchangeError("export_artifact_corrupt", 409)
    try:
        decoded = _export_cipher(key).decrypt(token.encode("ascii"))
    except (InvalidToken, UnicodeError) as error:
        raise ExchangeError("export_artifact_corrupt", 409) from error
    if not decoded.startswith(scope):
        raise ExchangeError("export_artifact_corrupt", 409)
    return decoded[len(scope):]


def _export_cipher(key: str | None) -> Fernet:
    if not isinstance(key, str):
        raise ExchangeError("export_storage_unavailable", 409)
    try:
        return Fernet(key.encode("ascii"))
    except (ValueError, UnicodeError) as error:
        raise ExchangeError("export_storage_unavailable", 409) from error


def _verifier_public_key(public_key: str | None) -> rsa.RSAPublicKey:
    if not isinstance(public_key, str) or not public_key:
        raise ExchangeError("export_verifier_unconfigured", 409)
    try:
        key = serialization.load_pem_public_key(public_key.encode("ascii"))
    except (UnicodeError, ValueError, UnsupportedAlgorithm) as error:
        raise ExchangeError("export_verifier_unconfigured", 409) from error
    if not isinstance(key, rsa.RSAPublicKey) or key.key_size < 2048:
        raise ExchangeError("export_verifier_unconfigured", 409)
    return key


def verifier_key_hash(public_key: str) -> str:
    key = _verifier_public_key(public_key)
    return sha256(key.public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)).hexdigest()


def verify_contractor_output(
    manifest: str, report: ContractorVerification, artifact_base64: str, *, public_key: str | None, max_bytes: int,
) -> bytes:
    return _verify_native_output(manifest, report, artifact_base64, public_key=public_key, max_bytes=max_bytes, contractor=True)


def verify_schedule_output(
    manifest: str, report: ScheduleVerification, artifact_base64: str, *, public_key: str | None, max_bytes: int,
) -> bytes:
    return _verify_native_output(manifest, report, artifact_base64, public_key=public_key, max_bytes=max_bytes, contractor=False)


def _verify_native_output(
    manifest: str, report: ContractorVerification | ScheduleVerification, artifact_base64: str, *,
    public_key: str | None, max_bytes: int, contractor: bool,
) -> bytes:
    kind = "contractor-schedule" if contractor else "schedule"
    if (not isinstance(report, dict) or set(report) != ContractorVerification.__required_keys__
            or type(report["schemaVersion"]) is not int or report["schemaVersion"] != 1
            or report["kind"] != kind or report["nativeFormat"] != _NATIVE_FORMAT
            or report["contractorFieldsVerified"] is not contractor
            or not all(report[flag] is True for flag in ("passed", "verifiedReadOnly"))):
        raise ExchangeError("invalid_export_verification", 422)
    writer = report["writer"]
    if (not isinstance(writer, dict) or set(writer) != NativeWriter.__required_keys__
            or type(writer["edition"]) is not int or writer["edition"] != 2019 or writer["editionConfirmed"] is not True
            or writer["architecture"] not in ("x86", "x64", "arm64")
            or not all(isinstance(writer[key], str) and _DESKTOP_VERSION.fullmatch(writer[key])
                       for key in ("version", "build"))):
        raise ExchangeError("invalid_export_verification", 422)
    frozen = json.loads(manifest)
    revision = frozen["revisionId"]
    manifest_hash = sha256(manifest.encode("utf-8")).hexdigest()
    if frozen["kind"] != kind or report["revisionId"] != revision or report["manifestSha256"] != manifest_hash:
        raise ExchangeError("export_manifest_mismatch", 409)

    artifact = mpp_import.decode_source(artifact_base64, "schedule.mpp", report["artifactSha256"], max_bytes=max_bytes)
    if not mpp_import.has_native_header(artifact):
        raise ExchangeError("wrong_format", 422)
    key = _verifier_public_key(public_key)
    signature = report["signature"]
    signature_bytes = (key.key_size + 7) // 8
    if not isinstance(signature, str) or len(signature) != 4 * ((signature_bytes + 2) // 3):
        raise ExchangeError("invalid_export_verification", 422)
    purpose = "contractor" if contractor else "internal"
    message = "\n".join((f"Dinext {purpose} MPP v1", revision, manifest_hash, report["artifactSha256"], _NATIVE_FORMAT,
                         "2019", writer["version"], writer["build"], writer["architecture"], "true")).encode("ascii")
    try:
        key.verify(base64.b64decode(signature, validate=True), message, padding.PKCS1v15(), hashes.SHA256())
    except (InvalidSignature, binascii.Error, ValueError) as error:
        raise ExchangeError("invalid_export_verification", 422) from error
    return artifact


def draft_manifest(revision_id: str, tasks: list[tuple[str, str]]) -> str:
    if (
        not 1 <= len(tasks) <= 5000
        or len({task_id for task_id, _ in tasks}) != len(tasks)
        or any(not _valid_line(title) for _, title in tasks)
    ):
        raise ExchangeError("unsupported_draft_tasks", 422)
    revision = UUID(revision_id)
    return json.dumps({
        "schemaVersion": 1,
        "kind": "draft",
        "revisionId": str(revision),
        "tasks": [{"taskId": str(uuid5(revision, task_id)), "name": title} for task_id, title in tasks],
    }, ensure_ascii=False, separators=(",", ":"))


def schedule_manifest(revision_id: str, snapshot: dict, *, accept_manual_summary_projection: bool = False,
                      date_only: bool = False) -> str:
    _, tasks, _ = _check_export_schedule(snapshot, accept_manual_summary_projection=accept_manual_summary_projection)
    if date_only and any(not task["manual"] for task in tasks.values()):
        raise ExchangeError("unsupported_export_schedule", 422)
    return _schedule_manifest(revision_id, "schedule", snapshot, date_only=date_only)


def contractor_schedule_manifest(revision_id: str, snapshot: dict, *, accept_manual_summary_projection: bool = False) -> str:
    """Build a native schedule from explicitly allowed fields and release-local aliases."""
    model, tasks, positions = _check_export_schedule(snapshot, accept_manual_summary_projection=accept_manual_summary_projection)
    if any(not _contractor_actual_dates_reproducible(task) for task in tasks.values()):
        raise ExchangeError("unsupported_export_schedule", 422)
    calendars = _calendar_aliases(snapshot["projectCalendar"], model)
    ordered_positions = sorted(positions.values(), key=lambda position: position["rowId"])
    task_ids = {row["taskUniqueId"]: index for index, row in enumerate(ordered_positions, 1)}
    resource_ids = {row["uniqueId"]: index for index, row in enumerate(model["resources"], 1)}
    exported_tasks, exported_positions = _contractor_tasks(tasks, ordered_positions, task_ids, calendars)
    projection = {
        "title": "Contractor schedule (draft)",
        **_fields(snapshot, "projectStart", "projectFinish", "scheduleFromStart"),
        "projectCalendar": calendars[snapshot["projectCalendar"]],
        "positions": exported_positions,
        "model": {
            "statusDate": model["statusDate"],
            "tasks": exported_tasks,
            "dependencies": [
                {**_fields(row, "type", "lagMinutes", "lagUnit"),
                 "fromUniqueId": task_ids[row["fromUniqueId"]], "toUniqueId": task_ids[row["toUniqueId"]]}
                for row in model["dependencies"]
            ],
            "resources": [
                {"uniqueId": index, "name": f"Resource {index}", "baseCalendar": calendars[row["baseCalendar"]]}
                for index, row in enumerate(model["resources"], 1)
            ],
            "assignments": [
                {**_fields(row, "units", "workMinutes", "actualWorkMinutes"), "uniqueId": index,
                 "taskUniqueId": task_ids[row["taskUniqueId"]], "resourceUniqueId": resource_ids[row["resourceUniqueId"]]}
                for index, row in enumerate(model["assignments"], 1)
            ],
            "weekdays": [
                {**_fields(row, "day", "working", "start1", "finish1", "start2", "finish2"),
                 "calendar": calendars[row["calendar"]]}
                for row in sorted(model["weekdays"], key=lambda row: (calendars[row["calendar"]], row["day"]))
            ],
            "exceptions": [
                {**_fields(row, "start", "finish", "type", "occurrences", "period"),
                 "calendar": calendars[row["calendar"]], "name": f"Exception {index}",
                 "shifts": [_fields(shift, "startMinute", "finishMinute") for shift in row["shifts"]]}
                for index, row in enumerate(model["exceptions"], 1)
            ],
        },
    }
    return _schedule_manifest(revision_id, "contractor-schedule", projection)


def contractor_identity_map(snapshot: dict) -> dict[str, dict[str, int]]:
    """Record what each release-local identifier represents in the source revision."""
    positions = sorted(snapshot["positions"], key=lambda position: position["rowId"])
    return {
        "tasks": {str(index): row["taskUniqueId"] for index, row in enumerate(positions, 1)},
        **{name: {str(index): row["uniqueId"] for index, row in enumerate(snapshot["model"][name], 1)}
           for name in ("resources", "assignments")},
    }


def _calendar_aliases(project_calendar: str, model: dict) -> dict[str, str]:
    names = {row["calendar"] for row in model["weekdays"]}
    referenced = {project_calendar, *(row["baseCalendar"] for row in model["resources"])}
    referenced.update(row["calendar"] for row in model["tasks"] if row["calendar"] is not None)
    # Project treats calendar names case-insensitively. Aliases must not turn an
    # ambiguous source name into two independent calendars.
    if names != referenced or len({name.casefold() for name in names}) != len(names):
        raise ExchangeError("unsupported_export_schedule", 422)
    ordered = [project_calendar, *sorted(names - {project_calendar})]
    return {name: f"Calendar {index}" for index, name in enumerate(ordered, 1)}


def _contractor_tasks(tasks: dict, positions: list[dict], task_ids: dict, calendars: dict) -> tuple[list[dict], list[dict]]:
    exported_tasks, exported_positions = [], []
    wbs_codes = {}
    sibling_counts = defaultdict(int)
    for position in positions:
        uid = position["taskUniqueId"]
        task = tasks[uid]
        parent = position["parentUniqueId"]
        sibling_counts[parent] += 1
        wbs = str(sibling_counts[parent]) if parent is None else f"{wbs_codes[parent]}.{sibling_counts[parent]}"
        wbs_codes[uid] = wbs
        index = task_ids[uid]
        exported_positions.append({"taskUniqueId": index, "rowId": index, "parentUniqueId": task_ids.get(parent)})
        exported_tasks.append({
            **_fields(task, "outlineLevel", "manual", "summary", "milestone", "type", "effortDriven"),
            "uniqueId": index,
            "name": f"Task {index}",
            "wbs": wbs,
            "calendar": calendars.get(task["calendar"]),
            "schedule": _fields(task["schedule"], "start", "finish", "durationMinutes", "critical",
                                "totalSlackMinutes", "freeSlackMinutes"),
            "baseline": _fields(task["baseline"], "start", "finish", "workMinutes"),
            "progress": _fields(task["progress"], "workMinutes", "actualWorkMinutes", "percentComplete", "percentWorkComplete"),
            "constraint": _fields(task["constraint"], "type", "date", "deadline"),
        })
    return exported_tasks, exported_positions


def _fields(row: dict, *names: str) -> dict:
    return {name: row[name] for name in names}


def _contractor_actual_dates_reproducible(task: dict) -> bool:
    progress = task["progress"]
    dates = progress.get("actualDates")
    if dates is None:
        return True
    # The contractor writer receives the numeric progress fields and forecast dates.
    percent = progress["percentComplete"] or 0
    start = task["schedule"]["start"] if percent > 0 else None
    finish = task["schedule"]["finish"] if percent == 100 else None
    return (mpp_import._date(dates["start"]) == mpp_import._date(start)
            and mpp_import._date(dates["finish"]) == mpp_import._date(finish))


def _check_export_schedule(snapshot: dict, *, accept_manual_summary_projection: bool = False) -> tuple[dict, dict[int, dict], dict[int, dict]]:
    # The snapshot comes from the validated, permission-checked schedule revision.
    model, tasks, positions = mpp_import._model(snapshot)
    native_tasks, _, issues = mpp_schedule.projection(
        snapshot, tasks, positions, mpp_import._date,
        accept_manual_summary_projection=accept_manual_summary_projection, allow_blank_manual_tasks=True,
    )
    if accept_manual_summary_projection:
        issues = _unverified_projection_issues(native_tasks, issues)
    start, finish = (mpp_import._date(snapshot[key]) for key in ("projectStart", "projectFinish"))
    if (issues or start is None or finish is None or start > finish or not _exportable_graph(model)
            or not any(task["schedule"]["durationMinutes"] is not None for task in tasks.values())
            or not all(_whole_minute(value) for value in (snapshot["projectStart"], snapshot["projectFinish"], model["statusDate"]))
            or any(not _exportable_task(task) for task in tasks.values())):
        raise ExchangeError("unsupported_export_schedule", 422)
    return model, tasks, positions


def _unverified_projection_issues(native_tasks: dict[int, dict], issues: list[dict]) -> list[dict]:
    """Allow minute differences within the day boundaries of a confirmed manual branch."""
    adjusted = {item["object"]["id"] for item in issues if item["code"] == "manual_summary_finish_projected"}
    if not adjusted:
        return issues
    affected = set(adjusted)
    for uid, task in native_tasks.items():
        if task["parentUid"] in affected:
            affected.add(uid)

    unverified = []
    for item in issues:
        if item["code"] == "manual_summary_finish_projected":
            continue
        if item["code"] == "task_outside_parent_schedule" and item["parentTask"]["manual"]:
            parent_id = item["parentTask"]["id"]
            parent = native_tasks[parent_id]
            task = native_tasks[item["object"]["id"]]
            if (parent_id in affected and all((parent["start"], parent["finish"], task["start"], task["finish"]))
                    and parent["start"] <= task["start"] and task["finish"] <= parent["finish"]):
                continue
        unverified.append(item)
    return unverified


def _whole_minute(value: str | None) -> bool:
    # _model already validated the local ISO timestamp. Check the full fraction,
    # including the seventh digit that the native client can represent.
    return value is None or (value[17:19] == "00" and not value[20:].strip("0"))


def _schedule_manifest(revision_id: str, kind: str, snapshot: dict, *, date_only: bool = False) -> str:
    try:
        return json.dumps({
            "schemaVersion": 1,
            "kind": kind,
            "revisionId": _uuid(revision_id),
            "snapshot": snapshot,
            **({"dateOnly": True} if date_only else {}),
        }, ensure_ascii=False, separators=(",", ":"), allow_nan=False)
    except ValueError as error:
        raise ExchangeError("invalid_mpp_extraction", 422) from error


def _exportable_graph(model: dict) -> bool:
    links = model["dependencies"]
    unique_edges = {(row["fromUniqueId"], row["toUniqueId"]) for row in links}
    assignments = model["assignments"]
    unique_assignments = {(row["taskUniqueId"], row["resourceUniqueId"]) for row in assignments}
    return (len(unique_edges) == len(links) and len(unique_assignments) == len(assignments)
            and all(abs(row["lagMinutes"]) <= 2**31 - 1 for row in links)
            and all(1440 not in (row["finish1"], row["finish2"]) for row in model["weekdays"])
            and all(shift["finishMinute"] != 1440 for row in model["exceptions"] for shift in row["shifts"]))


def _exportable_task(task: dict) -> bool:
    constraint = task["constraint"]
    kind = constraint["type"]
    schedule = task["schedule"]
    baseline = task["baseline"]
    dates = (schedule["start"], schedule["finish"], constraint["date"], constraint["deadline"],
             baseline["start"], baseline["finish"], *task["progress"].get("actualDates", {}).values())
    if (not _valid_line(task["wbs"]) or task["outlineLevel"] > 32767 or not all(map(_whole_minute, dates))
            or (task["milestone"] and schedule["durationMinutes"] != 0)):
        return False
    if task["summary"]:
        return all(value is None for value in (task["type"], task["effortDriven"], kind))
    return (type(task["effortDriven"]) is bool and type(kind) is int and 0 <= kind <= 7
            and (kind < 2 or constraint["date"] is not None))
