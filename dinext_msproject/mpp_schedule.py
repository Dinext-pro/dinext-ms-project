"""Validate the minute-resolution model separately from the native Task projection."""

from datetime import date
from graphlib import CycleError, TopologicalSorter

from dinext_msproject.exchange import ExchangeError, _valid_line

_WORKING_MINUTES = 3
_ELAPSED_MINUTES = 4
_WORKING_DAYS = 7
_MINUTE_LAG_UNITS = (_WORKING_MINUTES, _ELAPSED_MINUTES, _WORKING_DAYS)
_ZERO_LAG_UNITS = (*_MINUTE_LAG_UNITS, 5, 9, 11)
_RELATION_TYPES = (0, 1, 2, 3)


def issue(code: str, object_type: str, identifier=None, *, field=None, source=None, expected=None, delta=None,
          severity="block") -> dict:
    return {"code": code, "severity": severity, "object": {"type": object_type, "id": identifier},
            "field": field, "source": source, "expected": expected, "minutesDelta": delta}


def _shape(row: dict, *keys: str) -> None:
    if not isinstance(row, dict) or set(row) != set(keys):
        raise ExchangeError("invalid_mpp_extraction", 422)


def _native_id(value: object) -> bool:
    return type(value) is int and 0 < value <= 2147483647


def _shift(start: object, finish: object) -> bool:
    return type(start) is int and type(finish) is int and 0 <= start < finish <= 1440


def _intervals(shifts: list[tuple[object, object]]) -> bool:
    return (all(_shift(start, finish) for start, finish in shifts)
            and all(before[1] <= after[0] for before, after in zip(shifts, shifts[1:])))


def _calendar_issues(model: dict, project_calendar: str, date_value) -> list[dict]:
    issues = []
    ranges: dict[str, list[tuple[date, date]]] = {}
    days: dict[str, set[int]] = {}
    for row in model["weekdays"]:
        _shape(row, "calendar", "day", "working", "start1", "finish1", "start2", "finish2")
        name, day, working = row["calendar"], row["day"], row["working"]
        if not _valid_line(name) or type(day) is not int or day not in range(1, 8) or type(working) is not bool:
            raise ExchangeError("invalid_mpp_extraction", 422)
        shifts = [(row[key], row[f"finish{key[-1]}"]) for key in ("start1", "start2")
                  if row[key] is not None or row[f"finish{key[-1]}"] is not None]
        calendar_days = days.setdefault(name, set())
        if day in calendar_days or bool(shifts) != working or not _intervals(shifts):
            issues.append(issue("calendar_weekday_unverified", "calendar", name, source=row))
        calendar_days.add(day)
    referenced = {project_calendar}
    referenced.update(row["calendar"] for row in model["tasks"] if row["calendar"] is not None)
    referenced.update(row["baseCalendar"] for row in model["resources"])
    for name in sorted(referenced):
        if days.get(name, set()) != set(range(1, 8)):
            issues.append(issue("calendar_data_incomplete", "calendar", name))
    for row in model["exceptions"]:
        if set(row) == {"calendar", "name", "start", "finish"}:
            issues.append(issue("calendar_exception_schedule_unverified", "calendar", row["calendar"], source=row))
            continue
        _shape(row, "calendar", "name", "start", "finish", "type", "occurrences", "period", "shifts")
        start, finish = date_value(row["start"]), date_value(row["finish"])
        name, shifts = row["calendar"], row["shifts"]
        if not _valid_line(name) or not _valid_line(row["name"]) or not isinstance(shifts, list) or len(shifts) > 2:
            raise ExchangeError("invalid_mpp_extraction", 422)
        for shift in shifts:
            _shape(shift, "startMinute", "finishMinute")
        valid_range = (start is not None and finish is not None and start <= finish
                       and start.hour == start.minute == start.second == start.microsecond == 0
                       and finish.hour == finish.minute == finish.second == finish.microsecond == 0)
        if (not valid_range or name not in days or type(row["type"]) is not int or row["type"] != 1
                or type(row["period"]) is not int or row["period"] < 0
                or type(row["occurrences"]) is not int or row["occurrences"] < 1
                or (finish - start).days != (row["occurrences"] - 1) * max(1, row["period"])
                or (shifts and start != finish)
                or not _intervals([(shift["startMinute"], shift["finishMinute"]) for shift in shifts])):
            issues.append(issue("calendar_exception_schedule_unverified", "calendar", name, source=row))
        else:
            ranges.setdefault(name, []).append((start.date(), finish.date()))
    for name, periods in ranges.items():
        ordered = sorted(periods)
        if any(before[1] >= after[0] for before, after in zip(ordered, ordered[1:])):
            issues.append(issue("calendar_exceptions_overlap", "calendar", name))
    return issues


def _resource_issues(model: dict, tasks: dict[int, dict]) -> list[dict]:
    issues = []
    resources = set()
    unnamed = set()
    for row in model["resources"]:
        _shape(row, "uniqueId", "name", "baseCalendar")
        uid = row["uniqueId"]
        if (not _native_id(uid) or uid in resources or not _valid_line(row["baseCalendar"])
                or row["name"] != "" and not _valid_line(row["name"])):
            raise ExchangeError("invalid_mpp_extraction", 422)
        resources.add(uid)
        if row["name"] == "":
            unnamed.add(uid)
    seen = set()
    for row in model["assignments"]:
        _shape(row, "uniqueId", "taskUniqueId", "resourceUniqueId", "units", "workMinutes", "actualWorkMinutes")
        uid, task_id, resource_id = row["uniqueId"], row["taskUniqueId"], row["resourceUniqueId"]
        units, work, actual = row["units"], row["workMinutes"], row["actualWorkMinutes"]
        if (not all(_native_id(value) for value in (uid, task_id, resource_id)) or uid in seen
                or type(units) not in (int, float) or not 0 <= units <= 2147483647
                or type(work) is not int or type(actual) is not int or not 0 <= actual <= work):
            raise ExchangeError("invalid_mpp_extraction", 422)
        if task_id not in tasks or resource_id not in resources:
            issues.append(issue("broken_assignment", "assignment", uid, source=row))
        elif resource_id in unnamed:
            issues.append(issue("unnamed_assigned_resource", "assignment", uid, source=row))
        seen.add(uid)
    return issues


def _dependencies(rows: list[dict], tasks: dict[int, dict], date_value) -> tuple[list[dict], list[dict]]:
    issues, zero_lag = [], []
    graph, seen = TopologicalSorter(), set()
    for link in rows:
        _shape(link, "fromUniqueId", "toUniqueId", "type", "lagMinutes", "lagUnit")
        predecessor, successor, kind, lag, unit = (link[key] for key in ("fromUniqueId", "toUniqueId", "type", "lagMinutes", "lagUnit"))
        if not all(_native_id(uid) for uid in (predecessor, successor)) or type(kind) is not int or type(unit) is not int:
            raise ExchangeError("invalid_mpp_extraction", 422)
        identity = (predecessor, successor, kind)
        if predecessor == successor or predecessor not in tasks or successor not in tasks or kind not in _RELATION_TYPES:
            issues.append(issue("broken_dependency", "dependency", source=link))
            continue
        if identity in seen:
            issues.append(issue("duplicate_dependency", "dependency", source=link))
            continue
        seen.add(identity)
        graph.add(successor, predecessor)
        if (type(lag) not in (int, float) or not -(2**31) <= lag < 2**31 or int(lag) != lag
                or unit not in (_MINUTE_LAG_UNITS if lag else _ZERO_LAG_UNITS)):
            issues.append(issue("unsupported_minute_lag", "dependency", source=link))
        elif lag == 0:
            before = date_value(tasks[predecessor]["schedule"]["finish" if kind in (0, 1) else "start"])
            after = date_value(tasks[successor]["schedule"]["finish" if kind in (0, 2) else "start"])
            if before is not None and after is not None and after < before:
                issues.append(issue("source_zero_lag_conflict", "dependency", source=link))
            zero_lag.append({"fromUniqueId": predecessor, "toUniqueId": successor, "type": kind})
    try:
        tuple(graph.static_order())
    except CycleError:
        issues.append(issue("dependency_cycle", "project"))
    if len(zero_lag) != len(rows):
        zero_lag = []
    return zero_lag, issues


def _parent_date_issues(tasks: dict[int, dict], projection: dict[int, dict], dates: dict, parents: dict[int, int],
                        *, accept_manual_summary_projection: bool) -> list[dict]:
    issues = []
    finish_sources = {}
    edges = reversed(parents.items()) if accept_manual_summary_projection else parents.items()
    for uid, parent_id in edges:
        start, end = dates[uid]
        parent_start, parent_end = dates[parent_id]
        if start is None or end is None or parent_end is None:
            continue
        parent = tasks[parent_id]
        source_uid = finish_sources.get(uid, uid)
        effective_end = dates[source_uid][1]
        if effective_end.date() > parent_end.date():
            if accept_manual_summary_projection and parent["manual"]:
                previous_source = finish_sources.get(parent_id, parent_id)
                if effective_end > dates[previous_source][1]:
                    projection[parent_id]["finish"] = effective_end.date().isoformat()
                    finish_sources[parent_id] = source_uid
                if parent_start is None or start >= parent_start:
                    continue
                conflict = issue("task_outside_parent_schedule", "task", uid, field="start",
                                 source=tasks[uid]["schedule"], expected=parent["schedule"], severity="warning")
            else:
                conflict = issue("task_outside_native_parent_dates", "task", uid, field="finish",
                                 source=tasks[source_uid]["schedule"]["finish"], expected=parent_end.date().isoformat(),
                                 delta=(effective_end - parent_end).total_seconds() / 60)
        elif parent_start is not None and (start < parent_start or end > parent_end):
            conflict = issue("task_outside_parent_schedule", "task", uid, source=tasks[uid]["schedule"],
                             expected=parent["schedule"], severity="warning")
        else:
            continue
        conflict["parentTask"] = {"id": parent_id, "manual": parent["manual"], "finish": parent["schedule"]["finish"]}
        issues.append(conflict)
    for uid, source_uid in finish_sources.items():
        issues.append(issue("manual_summary_finish_projected", "task", uid, field="finish",
                            source=tasks[uid]["schedule"]["finish"], expected=projection[uid]["finish"],
                            delta=(dates[source_uid][1] - dates[uid][1]).total_seconds() / 60, severity="warning"))
    return issues


def _blank_manual_task(task: dict) -> bool:
    baseline, progress, constraint = (task[key] for key in ("baseline", "progress", "constraint"))
    return (task["manual"] and not task["summary"] and not task["milestone"] and task["calendar"] is None
            and task["type"] in (0, 1, 2) and type(task["effortDriven"]) is bool
            and all(value is None for value in task["schedule"].values())
            and constraint == {"type": 0, "date": None, "deadline": None}
            and baseline["start"] is None and baseline["finish"] is None and baseline["workMinutes"] in (None, 0)
            and all(progress[key] in (None, 0) for key in ("workMinutes", "actualWorkMinutes"))
            and progress["percentComplete"] == progress["percentWorkComplete"] == 0
            and all(value is None for value in progress.get("actualDates", {}).values()))


def _tasks(tasks: dict[int, dict], positions: dict[int, dict], date_value, *, allowed_blank_tasks: set[int],
           accept_manual_summary_projection: bool) -> tuple[dict[int, dict], list[dict]]:
    projection, issues, dates, parents = {}, [], {}, {}
    for uid in sorted(tasks, key=lambda key: positions[key]["rowId"]):
        task, position = tasks[uid], positions[uid]
        parent_id = position["parentUniqueId"]
        parent = tasks.get(parent_id)
        schedule = task["schedule"]
        start, end = (date_value(schedule[key]) for key in ("start", "finish"))
        duration = schedule["durationMinutes"]
        unsupported_milestone = task["milestone"] and (
            start != end or (task["summary"] and (task["manual"] or duration != 0))
        )
        dates[uid] = (start, end)
        if uid not in allowed_blank_tasks and (
            start is None or end is None or start > end or duration is None or duration < 0 or unsupported_milestone
        ):
            issues.append(issue("task_schedule_unverified", "task", uid, source=schedule))
        if parent_id is None:
            valid_parent = task["outlineLevel"] == 1
        else:
            valid_parent = (parent is not None and parent["summary"] and parent_id in projection
                            and parent["outlineLevel"] + 1 == task["outlineLevel"])
            if valid_parent:
                parents[uid] = parent_id
        if not valid_parent:
            issues.append(issue("invalid_outline_parent", "task", uid, source=parent_id))
        projection[uid] = {"subject": task["name"], "start": start.date().isoformat() if start else None,
                           "finish": end.date().isoformat() if end else None, "isGroup": task["summary"],
                           "isMilestone": task["milestone"] and not task["summary"], "parentUid": parent_id}
    issues.extend(_parent_date_issues(tasks, projection, dates, parents,
                                     accept_manual_summary_projection=accept_manual_summary_projection))
    return projection, issues


def projection(snapshot: dict, tasks: dict[int, dict], positions: dict[int, dict], date_value, *,
               accept_manual_summary_projection: bool = False, allow_blank_manual_tasks: bool = False) -> tuple[dict, list, list]:
    """Validate the source and prepare the native day-level projection."""
    model = snapshot["model"]
    allowed_blank_tasks = set()
    if allow_blank_manual_tasks:
        related_tasks = {uid for link in model["dependencies"] for uid in (link["fromUniqueId"], link["toUniqueId"])}
        related_tasks.update(row["taskUniqueId"] for row in model["assignments"])
        allowed_blank_tasks = {uid for uid, task in tasks.items() if uid not in related_tasks
                               and positions[uid]["parentUniqueId"] is None and _blank_manual_task(task)}
    native_tasks, issues = _tasks(tasks, positions, date_value, allowed_blank_tasks=allowed_blank_tasks,
                                  accept_manual_summary_projection=accept_manual_summary_projection)
    issues.extend(_resource_issues(model, tasks))
    issues.extend(_calendar_issues(model, snapshot["projectCalendar"], date_value))
    native_links, link_issues = _dependencies(model["dependencies"], tasks, date_value)
    issues.extend(link_issues)
    if not snapshot["scheduleFromStart"]:
        issues.append(issue("schedule_from_finish", "project"))
    return native_tasks, native_links, issues
