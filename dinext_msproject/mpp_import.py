"""Review a native Desktop extraction before writing the supported task subset."""

import base64
import binascii
import hmac
import re
from collections.abc import Callable
from copy import deepcopy
from datetime import datetime
from hashlib import sha256

from dinext_msproject import mpp_schedule, rules
from dinext_msproject.exchange import ExchangeError, _digest, _valid_line
from dinext_msproject.mpp_schedule import issue as _issue
from dinext_msproject.profiles import _column_kind

_OLE_SIGNATURE = bytes.fromhex("d0cf11e0a1b11ae1")
_HASH = re.compile(r"[0-9a-f]{64}")
_NATIVE_FORMAT = re.compile(r"MSProject\.MPP(?:\.\d+)?", re.IGNORECASE)
_DATETIME = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?", re.ASCII)
_MODEL_ARRAYS = ("tasks", "dependencies", "assignments", "resources", "weekdays", "exceptions")
_SCHEDULE = ("start", "finish", "durationMinutes", "critical", "totalSlackMinutes", "freeSlackMinutes")
_PROGRESS_MINUTE_FIELDS = ("workMinutes", "actualWorkMinutes")
_PROGRESS_FIELDS = (*_PROGRESS_MINUTE_FIELDS, "percentComplete", "percentWorkComplete")
_PROFILE_IDENTITY = ("profileId", "profileVersion", "templateVersion", "profileHash", "rulesVersion")
_MAX_ROWS = 5000
_REJECTED = ("wrong_format", "unsupported_mpp_format", "corrupt_mpp", "password_protected",
             "desktop_open_failed", "desktop_extraction_failed", "source_changed")
_EXTRACTED = ("compatibility_review_required", "unsupported_model", "schedule_review_required")


def decode_source(content: str, filename: str, expected_sha256: str, *, max_bytes: int) -> bytes:
    raw = decode_upload(content, filename, max_bytes=max_bytes)
    if not isinstance(expected_sha256, str) or not _HASH.fullmatch(expected_sha256):
        raise ExchangeError("invalid_source_digest", 422)
    if not hmac.compare_digest(sha256(raw).hexdigest(), expected_sha256):
        raise ExchangeError("source_digest_mismatch", 422)
    return raw


def decode_upload(content: str, filename: str, *, max_bytes: int) -> bytes:
    if not _valid_line(filename) or any(c in filename for c in ("/", "\\")) or not filename.lower().endswith(".mpp"):
        raise ExchangeError("invalid_source_name", 422)
    if not isinstance(content, str) or not content:
        raise ExchangeError("source_required", 422)
    if len(content) > 4 * ((max_bytes + 2) // 3):
        raise ExchangeError("source_too_large", 413)
    try:
        raw = base64.b64decode(content, validate=True)
    except (binascii.Error, ValueError) as error:
        raise ExchangeError("invalid_source_encoding", 422) from error
    if len(raw) > max_bytes:
        raise ExchangeError("source_too_large", 413)
    return raw


def has_native_header(source: bytes) -> bool:
    return len(source) >= 512 and source.startswith(_OLE_SIGNATURE)


def _require(valid: bool, code: str = "invalid_mpp_extraction") -> None:
    if not valid:
        raise ExchangeError(code, 422)


def _record(value: object, *fields: str) -> dict:
    _require(isinstance(value, dict) and set(value) == set(fields))
    return value


def _rows(value: object) -> list[dict]:
    _require(isinstance(value, list) and len(value) <= _MAX_ROWS and all(isinstance(row, dict) for row in value))
    return value


def _positive_id(value: object) -> bool:
    return type(value) is int and 0 < value <= 2147483647


def _indexed(rows: list[dict], field: str, duplicate_code: str) -> dict[int, dict]:
    index = {}
    for row in rows:
        identifier = row.get(field)
        _require(_positive_id(identifier))
        _require(identifier not in index, duplicate_code)
        index[identifier] = row
    return index


def _date(value: object) -> datetime | None:
    if value is None:
        return None
    _require(isinstance(value, str) and bool(_DATETIME.fullmatch(value)))
    try:
        seconds, _, fraction = value.partition(".")
        if fraction:
            seconds += "." + fraction.ljust(6, "0")[:6]
        return datetime.fromisoformat(seconds)
    except ValueError as error:
        raise ExchangeError("invalid_mpp_extraction", 422) from error


def _model(snapshot: object) -> tuple[dict, dict[int, dict], dict[int, dict]]:
    snap = _record(snapshot, "title", "projectStart", "projectFinish", "scheduleFromStart", "projectCalendar",
                   "model", "positions")
    _require(_valid_line(snap["title"]) and _valid_line(snap["projectCalendar"])
             and type(snap["scheduleFromStart"]) is bool)
    _date(snap["projectStart"])
    _date(snap["projectFinish"])
    model = _record(snap["model"], "statusDate", *_MODEL_ARRAYS)
    _date(model["statusDate"])
    for key in _MODEL_ARRAYS:
        _rows(model[key])
    tasks = _indexed(model["tasks"], "uniqueId", "duplicate_mpp_task_id")
    positions = _indexed(_rows(snap["positions"]), "taskUniqueId", "duplicate_mpp_task_position")
    _require(set(tasks) == set(positions))
    seen_rows = set()
    for uid, task in tasks.items():
        _record(task, "uniqueId", "name", "wbs", "outlineLevel", "manual", "summary", "milestone", "type", "effortDriven",
                "calendar", "schedule", "baseline", "progress", "constraint")
        _require(_valid_line(task["name"]) and isinstance(task["wbs"], str) and _positive_id(task["outlineLevel"])
                 and all(type(task[key]) is bool for key in ("manual", "summary", "milestone")))
        schedule = _record(task["schedule"], *_SCHEDULE)
        for name in ("start", "finish"):
            _date(schedule[name])
        for name in ("durationMinutes", "totalSlackMinutes", "freeSlackMinutes"):
            _require(schedule[name] is None or type(schedule[name]) is int)
        _require(schedule["critical"] is None or type(schedule["critical"]) is bool)
        baseline = _record(task["baseline"], "start", "finish", "workMinutes")
        _date(baseline["start"])
        _date(baseline["finish"])
        _require(baseline["workMinutes"] is None or type(baseline["workMinutes"]) is int)
        progress = task["progress"]
        optional_fields = ("actualDates",) if isinstance(progress, dict) and "actualDates" in progress else ()
        _record(progress, *_PROGRESS_FIELDS, *optional_fields)
        _require(all(progress[field] is None or type(progress[field]) is int for field in _PROGRESS_FIELDS))
        if optional_fields:
            actual_dates = _record(progress["actualDates"], "start", "finish")
            _date(actual_dates["start"])
            _date(actual_dates["finish"])
        constraint = _record(task["constraint"], "type", "date", "deadline")
        _date(constraint["date"])
        _date(constraint["deadline"])
        _require(constraint["type"] is None or type(constraint["type"]) is int)
        _require(task["type"] is None or type(task["type"]) is int)
        _require(task["effortDriven"] is None or type(task["effortDriven"]) is bool)
        _require(task["calendar"] is None or _valid_line(task["calendar"]))
        position = _record(positions[uid], "taskUniqueId", "rowId", "parentUniqueId")
        _require(_positive_id(position["rowId"]) and position["rowId"] not in seen_rows
                 and (position["parentUniqueId"] is None or _positive_id(position["parentUniqueId"])))
        seen_rows.add(position["rowId"])
    return model, tasks, positions


def _compare(saved: dict[int, dict], recalculated: dict[int, dict], report: list[dict], *, schedule_projection: bool) -> None:
    for uid in sorted(saved.keys() | recalculated.keys()):
        before, after = saved.get(uid), recalculated.get(uid)
        if before is None or after is None:
            report.append(_issue("source_task_set_changed", "task", uid, source=before is not None,
                                 expected=after is not None))
            continue
        if any(before[key] != after[key] for key in before if key not in ("schedule", "progress")):
            report.append(_issue("source_task_changed", "task", uid))
        _compare_progress(uid, before["progress"], after["progress"], report)
        for field in _SCHEDULE:
            original, calculated = before["schedule"][field], after["schedule"][field]
            if original == calculated:
                continue
            delta = None
            if field in ("start", "finish") and original is not None and calculated is not None:
                delta = (_date(calculated) - _date(original)).total_seconds() / 60
            severity = "warning" if schedule_projection and field in ("critical", "totalSlackMinutes", "freeSlackMinutes") else "block"
            report.append(_issue("source_schedule_changed", "task", uid, field=field, source=original,
                                 expected=calculated, delta=delta, severity=severity))


def _compare_progress(uid: int, before: dict, after: dict, report: list[dict]) -> None:
    for field in _PROGRESS_FIELDS:
        original, calculated = before[field], after[field]
        if original == calculated:
            continue
        delta = None
        if field in _PROGRESS_MINUTE_FIELDS and original is not None and calculated is not None:
            delta = calculated - original
        report.append(_issue("source_task_progress_changed", "task", uid, field=f"progress.{field}",
                             source=original, expected=calculated, delta=delta))
    _compare_actual_dates(uid, before.get("actualDates"), after.get("actualDates"), report)


def _compare_actual_dates(uid: int, before: dict | None, after: dict | None, report: list[dict]) -> None:
    if before == after:
        return
    if before is None or after is None:
        report.append(_issue("source_task_actual_date_changed", "task", uid, field="progress.actualDates",
                             source=before, expected=after))
        return
    for field in ("start", "finish"):
        original, calculated = before[field], after[field]
        if original == calculated:
            continue
        delta = None
        if original is not None and calculated is not None:
            seconds = (_date(calculated) - _date(original)).total_seconds()
            # Project timestamps can include a seventh fractional digit.
            seconds += (int(calculated[26:] or "0") - int(original[26:] or "0")) * 1e-7
            if not seconds:
                continue
            delta = seconds / 60
        report.append(_issue("source_task_actual_date_changed", "task", uid, field=f"progress.actualDates.{field}",
                             source=original, expected=calculated, delta=delta))


def _unsupported_task(task: dict, position: dict) -> list[str]:
    schedule, baseline, progress, constraint = (task[key] for key in ("schedule", "baseline", "progress", "constraint"))
    unsupported = []
    if task["summary"] or task["milestone"] or task["outlineLevel"] != 1 or position["parentUniqueId"] is not None:
        unsupported.append("task_structure_not_supported")
    if (any(schedule[key] is not None for key in ("start", "finish", "critical", "totalSlackMinutes", "freeSlackMinutes"))
            or schedule["durationMinutes"] not in (None, 0) or not task["manual"] or task["calendar"] is not None
            or task["type"] not in (None, 0) or task["effortDriven"] is True):
        unsupported.append("task_schedule_not_supported")
    if baseline["start"] is not None or baseline["finish"] is not None or baseline["workMinutes"] not in (None, 0):
        unsupported.append("task_baseline_not_supported")
    if (any(progress[field] not in (None, 0) for field in _PROGRESS_FIELDS)
            or any(value is not None for value in progress.get("actualDates", {}).values())):
        unsupported.append("task_progress_not_supported")
    if constraint["date"] is not None or constraint["deadline"] is not None or constraint["type"] not in (None, 0):
        unsupported.append("task_constraint_not_supported")
    return unsupported


def _resource_review(model: dict, bindings: dict, worker_access: Callable[[str], bool], issues: list[dict], *,
                     schedule_projection: bool) -> list[dict]:
    resources = _indexed(model["resources"], "uniqueId", "duplicate_mpp_resource_id")
    if set(bindings) - {str(uid) for uid in resources}:
        issues.append(_issue("unknown_resource_binding", "project"))
    result = []
    for uid, row in sorted(resources.items()):
        _require(_valid_line(row.get("name")) or schedule_projection and row.get("name") == "")
        binding = bindings.get(str(uid))
        if binding is None:
            if not schedule_projection:
                issues.append(_issue("resource_binding_required", "resource", uid, source=row["name"]))
        elif row["name"] == "":
            issues.append(_issue("unnamed_resource_binding", "resource", uid))
        elif binding["kind"] == "worker" and not worker_access(binding["workerId"]):
            issues.append(_issue("worker_unavailable", "resource", uid, source=binding["workerId"]))
        elif not schedule_projection:
            issues.append(_issue("resource_not_supported", "resource", uid, source=row["name"]))
        result.append({"sourceResourceId": uid, "sourceName": row["name"], "selection": binding})
    return result


def _calendar_review(calendar: str, model: dict, issues: list[dict]) -> set[str]:
    days: dict[str, list[int]] = {calendar: []}
    for weekday in model["weekdays"]:
        name, day = weekday.get("calendar"), weekday.get("day")
        _require(_valid_line(name) and type(day) is int and 1 <= day <= 7)
        days.setdefault(name, []).append(day)
    for exception in model["exceptions"]:
        name = exception.get("calendar")
        _require(_valid_line(name))
        days.setdefault(name, [])
    for name, weekdays in days.items():
        if sorted(weekdays) != list(range(1, 8)):
            issues.append(_issue("calendar_data_incomplete", "calendar", name, source=weekdays))
    return set(days)


def _schedule_dates(task: dict | None) -> dict | None:
    if task is None:
        return None
    return {key: task["schedule"][key] for key in ("start", "finish")}


def valid_worker_bindings(bindings: object) -> bool:
    if not isinstance(bindings, dict) or len(bindings) > _MAX_ROWS:
        return False
    return all(
        isinstance(uid, str) and re.fullmatch(r"[1-9][0-9]{0,9}", uid) and isinstance(choice, dict)
        and (choice == {"kind": "external"} or (
            set(choice) == {"kind", "workerId"} and choice["kind"] == "worker" and _valid_line(choice["workerId"])
        )) for uid, choice in bindings.items()
    )


def _task_text(value: object, saved: dict[int, dict], recalculated: dict[int, dict], *, legacy_text8: bool) -> dict:
    required = ("onOpen", "recalculated") if legacy_text8 else ("column", "onOpen", "recalculated")
    capture = _record(value, *required)
    column = "pjTaskText8" if legacy_text8 else capture["column"]
    _require(_column_kind(column) == "text")
    for phase, tasks in (("onOpen", saved), ("recalculated", recalculated)):
        values = capture[phase]
        _require(isinstance(values, dict) and values.keys() == {str(uid) for uid in tasks}
                 and all(isinstance(code, str) and len(code) <= 255 for code in values.values()))
    return {**capture, "column": column}


def _profile_task_types(profile: dict, capture: dict | None, edition: int | None, issues: list[dict], *,
                        schedule_projection: bool) -> dict[int, tuple[str, str | None, str | None]]:
    definition = profile["profile"]
    mappings, active_rules = definition.get("mappings", []), definition.get("rules", [])
    if not mappings and not active_rules and capture is None:
        return {}
    mapping = mappings[0] if len(mappings) == 1 else {}
    transform = mapping.get("transform", {})
    target = mapping.get("target", {})
    column = target.get("field")
    catalog = profile["catalogs"].get(transform.get("catalog"))
    if (schedule_projection or mapping.get("direction") != "import"
            or mapping.get("source") != {"doctype": "Task", "field": "type"}
            or target.get("entity") != "Task" or _column_kind(column) != "text"
            or transform.get("id") != "lookupByCode" or transform.get("version") != 1 or catalog is None
            or capture is None):
        issues.append(_issue("profile_fields_not_extracted", "profile", profile["profileId"], field=mapping.get("key")))
        return {}
    key = mapping["key"]
    if capture["column"] != column:
        issues.append(_issue("profile_text_slot_mismatch", "profile", profile["profileId"], field=key,
                             source=capture["column"], expected=column))
        return {}
    if edition != 2019:
        code = "profile_text8_reader_unsupported" if column == "pjTaskText8" else "profile_text_reader_unsupported"
        issues.append(_issue(code, "profile", profile["profileId"], field=key))
        return {}

    resolved = {}
    for uid, value in capture["onOpen"].items():
        task_id = int(uid)
        if capture["recalculated"].get(uid) != value:
            issues.append(_issue("source_profile_value_changed", "task", task_id, field=key))
            continue
        code = value if value != "" else None
        try:
            task_type = rules.catalog_lookup(catalog["entries"], code, import_to_dinext=True)
        except ExchangeError as error:
            issues.append(_issue(error.code, "task", task_id, field=key))
            continue
        violations = rules.evaluate_rules(active_rules, {key: code}, online=True)
        for violation in violations:
            issue = _issue(violation["code"], "task", task_id, field=violation["field"], severity=violation["severity"])
            issues.append({**issue, "ruleId": violation["id"]})
        if not any(violation["severity"] == "block" for violation in violations):
            resolved[task_id] = (key, code, task_type)
    return resolved


def review(extracted: dict, profile: dict, worker_bindings: dict, *, compatibility_confirmed: bool,
           worker_access: Callable[[str], bool] = lambda _id: False,
           schedule_projection: bool = False, accept_additional_baseline_loss: bool = False,
           accept_manual_summary_projection: bool = False) -> tuple[dict, dict[int, dict]]:
    _require(isinstance(extracted, dict) and type(extracted.get("schemaVersion")) is int
             and extracted["schemaVersion"] == 1)
    _require(valid_worker_bindings(worker_bindings), "invalid_worker_bindings")
    _require(all(type(flag) is bool for flag in (compatibility_confirmed, schedule_projection,
                                                 accept_additional_baseline_loss, accept_manual_summary_projection)))
    status = extracted.get("status")
    if status in _REJECTED:
        detail = {key: extracted[key] for key in ("failure", "hResult") if _valid_line(extracted.get(key))}
        return {"status": status, "issues": [_issue(status, "source", source=detail or None)]}, {}
    _require(status in _EXTRACTED and extracted.get("readOnly") is True)
    text_fields = {"taskText", "taskText8"} & extracted.keys()
    return_fields = {"returnReference"} & extracted.keys()
    _require(len(text_fields) <= 1)
    _record(extracted, "schemaVersion", "status", "sourceSha256", "format", "nativeFormat", "reader", "readOnly",
            "authorVersion", "onOpen", "recalculated", "issues", "scheduleDifferences", "inspectionCopyUnchanged",
            "calculationBeforeOpen", "calculationAfterOpen", "failure", "hResult", *text_fields, *return_fields)
    _require(isinstance(extracted["nativeFormat"], str) and bool(_NATIVE_FORMAT.fullmatch(extracted["nativeFormat"]))
             and isinstance(extracted["format"], str) and extracted["format"].lower() in ("msproject.mpp14", "msproject.mpp.14"))
    _require(extracted["inspectionCopyUnchanged"] is True and extracted["calculationBeforeOpen"] == "manual"
             and extracted["calculationAfterOpen"] == "explicit" and extracted["failure"] is None)
    reader = _record(extracted["reader"], "edition", "version", "build", "architecture", "editionConfirmed")
    _require(_valid_line(reader["version"]) and reader["architecture"] in ("x86", "x64")
             and type(reader["editionConfirmed"]) is bool and reader["edition"] in (None, 2019, 2021, 2024)
             and (reader["build"] is None or _valid_line(reader["build"]))
             and (extracted["authorVersion"] is None or _valid_line(extracted["authorVersion"])))
    snap, recalculated = extracted["onOpen"], extracted["recalculated"]
    model, tasks, positions = _model(snap)
    adjusted, new_tasks, new_positions = _model(recalculated)
    capture = None
    if text_fields:
        field = next(iter(text_fields))
        capture = _task_text(extracted[field], tasks, new_tasks, legacy_text8=field == "taskText8")
    issues = []
    if not compatibility_confirmed:
        issues.append(_issue("compatibility_confirmation_required", "source"))
    desktop_issues = _rows(extracted["issues"])
    if status == "schedule_review_required" or status == "unsupported_model" and not desktop_issues:
        issues.append(_issue("desktop_review_required", "source", source=status))
    for item in desktop_issues:
        code, uid = item.get("code"), item.get("taskUniqueId")
        _require(_valid_line(code) and (uid is None or _positive_id(uid)))
        if (code == "incomplete_task_schedule" and uid in tasks and uid in new_tasks
                and not _unsupported_task(tasks[uid], positions[uid])
                and not _unsupported_task(new_tasks[uid], new_positions[uid])):
            issue = _issue("source_task_unscheduled", "task", uid)
            issue["severity"] = "warning"
            issues.append(issue)
        elif code == "additional_baseline" and schedule_projection and uid in tasks and uid in new_tasks:
            code = "additional_baseline_in_source_only" if accept_additional_baseline_loss else code
            issues.append(_issue(code, "task", uid, field="baseline", source=item,
                                 expected={"retainedIn": "sourceMpp"},
                                 severity="warning" if accept_additional_baseline_loss else "block"))
        elif code == "unsupported_manual_schedule_text" and uid in tasks and item.get("field") in ("start", "finish", "durationMinutes"):
            issues.append(_issue(code, "task", uid, field=item["field"]))
        else:
            issues.append(_issue(code, "source", uid, source=item))
    if any(item.get("requiresReview") is not False for item in _rows(extracted["scheduleDifferences"])):
        issues.append(_issue("desktop_schedule_review_required", "source"))
    _compare(tasks, new_tasks, issues, schedule_projection=schedule_projection)
    if positions != new_positions or any(model[key] != adjusted[key] for key in model if key != "tasks"):
        issues.append(_issue("source_model_changed", "project"))
    if any(snap[key] != recalculated[key] for key in ("projectStart", "projectFinish", "projectCalendar", "scheduleFromStart")):
        issues.append(_issue("source_project_schedule_changed", "project"))
    if not tasks:
        issues.append(_issue("empty_source_plan", "project"))
    if schedule_projection:
        _, _, source_issues = mpp_schedule.projection(snap, tasks, positions, _date,
                                                      accept_manual_summary_projection=accept_manual_summary_projection)
        native_tasks, native_relations, calculated_issues = mpp_schedule.projection(
            recalculated, new_tasks, new_positions, _date, accept_manual_summary_projection=accept_manual_summary_projection)
        issues.extend(source_issues)
        issues.extend(item for item in calculated_issues if item not in source_issues)
        issues.append(_issue("native_minute_recalculation_unverified", "project", severity="warning"))
        if model["dependencies"] and not native_relations:
            issues.append(_issue("minute_dependencies_retained_in_revision", "project", severity="warning"))
        if model["assignments"] or model["resources"]:
            issues.append(_issue("resource_assignments_retained_in_revision", "project", severity="warning"))
    else:
        for uid, task in tasks.items():
            for code in _unsupported_task(task, positions[uid]):
                issues.append(_issue(code, "task", uid, source=task["schedule"] if code == "task_schedule_not_supported" else None))
        for link in model["dependencies"]:
            ends = [link.get(field) for field in ("fromUniqueId", "toUniqueId")]
            _require(all(_positive_id(value) for value in ends))
            code = "dependency_not_supported" if all(uid in tasks for uid in ends) and ends[0] != ends[1] else "broken_dependency"
            issues.append(_issue(code, "dependency", source=link))
    resources = _resource_review(model, worker_bindings, worker_access, issues, schedule_projection=schedule_projection)
    assignments = _indexed(model["assignments"], "uniqueId", "duplicate_mpp_assignment_id")
    if not schedule_projection:
        resource_ids = {value["sourceResourceId"] for value in resources}
        for uid, assignment in assignments.items():
            task_id, resource_id = assignment.get("taskUniqueId"), assignment.get("resourceUniqueId")
            _require(_positive_id(task_id) and _positive_id(resource_id))
            code = "assignment_not_supported" if task_id in tasks and resource_id in resource_ids else "broken_assignment"
            issues.append(_issue(code, "assignment", uid, source=assignment))
    calendars = _calendar_review(snap["projectCalendar"], model, issues)
    if not schedule_projection and (len(calendars) > 1 or model["exceptions"] or model["statusDate"] is not None or not snap["scheduleFromStart"]):
        issues.append(_issue("project_calendar_not_supported", "project", source=sorted(calendars)))
    profile_values = _profile_task_types(profile, capture, reader["edition"], issues,
                                        schedule_projection=schedule_projection)
    sections = sum(task["summary"] for task in tasks.values())
    milestones = sum(task["milestone"] and not task["summary"] for task in tasks.values())
    counts = {"sections": sections, "tasks": len(tasks) - sections - milestones, "milestones": milestones,
              "dependencies": len(model["dependencies"]), "calendars": len(calendars),
              "resources": len(resources), "assignments": len(model["assignments"])}
    order = sorted(tasks, key=lambda uid: positions[uid]["rowId"])
    rows = []
    insert_tasks = {}
    for uid in order:
        task = tasks[uid]
        recalculated_task = new_tasks.get(uid)
        kind = "section" if task["summary"] else "milestone" if task["milestone"] else "task"
        row = {**positions[uid], "name": task["name"], "kind": kind, "wbs": task["wbs"],
               "stored": _schedule_dates(task), "recalculated": _schedule_dates(recalculated_task),
               "baseline": dict(task["baseline"]), "progress": deepcopy(task["progress"]),
               "recalculatedProgress": deepcopy(recalculated_task["progress"]) if recalculated_task is not None else None}
        fields = {"subject": task["name"]}
        if uid in profile_values:
            key, code, task_type = profile_values[uid]
            row["customValues"] = {key: code}
            fields["type"] = task_type
        rows.append(row)
        insert_tasks[uid] = fields
    result = {"status": status, "authorVersion": extracted["authorVersion"], "title": snap["title"], "period": {
        "stored": {"start": snap["projectStart"], "finish": snap["projectFinish"]},
        "recalculated": {"start": recalculated["projectStart"], "finish": recalculated["projectFinish"]},
    }, "counts": counts, "reader": reader, "tasks": rows, "resources": resources, "issues": issues}
    if schedule_projection:
        result.update({"projectionMode": "schedule_reference", "nativeRelations": native_relations})
        return result, native_tasks
    return result, insert_tasks


def profile_pin(profile: dict) -> dict:
    return {**{key: profile[key] for key in _PROFILE_IDENTITY},
            "catalogVersions": {alias: item["version"] for alias, item in profile["catalogs"].items()}}


def revision_snapshot(extracted: dict, profile: dict, worker_bindings: dict, task_ids: dict[str, str], *,
                      accept_manual_summary_projection: bool = False) -> dict:
    stored, recalculated = extracted["onOpen"], extracted["recalculated"]
    for snapshot in (stored, recalculated):
        _, tasks, positions = _model(snapshot)
        _require(set(task_ids) == {str(uid) for uid in tasks})
        _, _, issues = mpp_schedule.projection(snapshot, tasks, positions, _date,
                                               accept_manual_summary_projection=accept_manual_summary_projection)
        if any(item["severity"] == "block" for item in issues):
            raise ExchangeError("mpp_schedule_unverified", 422)
    revision = {"schemaVersion": 1, "sourceSha256": extracted["sourceSha256"], "workerBindings": deepcopy(worker_bindings),
                "profile": profile_pin(profile), "stored": deepcopy(stored), "recalculated": deepcopy(recalculated),
                "taskIds": dict(task_ids)}
    if accept_manual_summary_projection:
        revision["manualSummaryProjection"] = True
    return revision


def request_hash(extracted: dict, filename: str, profile_id: str | None, worker_bindings: dict,
                 compatibility_confirmed: bool, *, accept_default_dates: bool = False, schedule_projection: bool = False,
                 accept_additional_baseline_loss: bool = False, accept_manual_summary_projection: bool = False) -> str:
    try:
        data = ["mpp-initial-import", 1, extracted, filename, profile_id, worker_bindings, compatibility_confirmed,
                accept_default_dates]
        if schedule_projection:
            data.append("schedule_reference")
        if accept_additional_baseline_loss:
            data.append("accept_additional_baseline_loss")
        if accept_manual_summary_projection:
            data.append("accept_manual_summary_projection")
        return _digest(data)
    except (ValueError, TypeError, UnicodeError, RecursionError) as error:
        raise ExchangeError("invalid_mpp_extraction", 422) from error


def preview_token(secret: bytes, scope: list[str], request: str, profile: dict, target_dates: dict | None = None) -> str:
    digest = _digest(["mpp-import-preview", 1, scope, request, profile_pin(profile), target_dates])
    return hmac.new(secret, digest.encode("ascii"), sha256).hexdigest()
