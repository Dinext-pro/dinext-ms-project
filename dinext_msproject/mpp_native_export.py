"""Project a bounded, date-only Dinext schedule onto a declared weekly calendar."""

from collections import defaultdict
from datetime import date, datetime, time, timedelta
from math import isclose, isfinite

from dinext_msproject.exchange import ExchangeError

_CALENDAR = "Project calendar"
_DATE_CALENDAR = "Calendar dates"
_DEPENDENCY_TYPES = {"FF": 0, "FS": 1, "SF": 2, "SS": 3}
_DAY = timedelta(days=1)


def native_schedule(
    rows: list[dict], working_week: list[list[list[int]]], calendar_period: tuple[date, date],
    holidays: set[date],
) -> tuple[dict, dict[str, str]]:
    """Retain the stored dates of an unassigned chain of automatic FS0 tasks."""
    week = validate_working_week(working_week)
    first_day, last_day = calendar_period
    if first_day > last_day or any(not first_day <= day <= last_day for day in holidays):
        raise ExchangeError("native_schedule_calendar_range", 422)

    task_ids = {}
    tasks = []
    previous_finish = None
    for uid, row in enumerate(_ordered_chain(rows), 1):
        if not row["start"] or not row["finish"]:
            raise ExchangeError("native_schedule_dates_incompatible", 422)
        start, finish = date.fromisoformat(row["start"]), date.fromisoformat(row["finish"])
        if not first_day <= start <= finish <= last_day:
            raise ExchangeError("native_schedule_calendar_range", 422)
        start_shifts, finish_shifts = week[start.weekday()], week[finish.weekday()]
        if not start_shifts or not finish_shifts or start in holidays or finish in holidays:
            raise ExchangeError("native_schedule_dates_incompatible", 422)
        if previous_finish is not None and (
            start <= previous_finish or _working_minutes(previous_finish + _DAY, start - _DAY, week, holidays)
        ):
            raise ExchangeError("native_schedule_dates_incompatible", 422)
        duration = _working_minutes(start, finish, week, holidays)
        hours = row["planning"]["expected_time"]
        if not isfinite(hours) or (hours and not isclose(hours * 60, duration, rel_tol=0, abs_tol=1e-6)):
            raise ExchangeError("native_schedule_duration_mismatch", 422)
        tasks.append(_task(uid, _timestamp(start, start_shifts[0][0]),
                           _timestamp(finish, finish_shifts[-1][1]), duration))
        task_ids[str(uid)] = row["taskId"]
        previous_finish = finish

    return {
        "title": "Dinext schedule draft",
        "projectStart": tasks[0]["schedule"]["start"],
        "projectFinish": tasks[-1]["schedule"]["finish"],
        "scheduleFromStart": True,
        "projectCalendar": _CALENDAR,
        "positions": [{"taskUniqueId": uid, "rowId": uid, "parentUniqueId": None}
                      for uid in range(1, len(tasks) + 1)],
        "model": {
            "statusDate": None,
            "tasks": tasks,
            "dependencies": [{"fromUniqueId": uid - 1, "toUniqueId": uid, "type": 1, "lagMinutes": 0, "lagUnit": 3}
                             for uid in range(2, len(tasks) + 1)],
            "resources": [],
            "assignments": [],
            "weekdays": [_weekday(day, week[(day - 2) % 7]) for day in range(1, 8)],
            "exceptions": [_exception(index, day) for index, day in enumerate(sorted(holidays), 1)],
        },
    }, task_ids


def dated_task_tree(rows: list[dict], working_week: list[list[list[int]]], holidays: set[date]) -> tuple[dict, dict[str, str]]:
    """Keep the plan shown in Desk where the source stores days and an outline."""
    week = validate_working_week(working_week)
    shifts = next(shifts for shifts in week if shifts)
    every_day = [shifts] * 7
    workday_minutes = sum(finish - start for start, finish in shifts)
    children = defaultdict(list)
    for row in rows:
        children[row["parentTaskId"]].append(row)

    positions, tasks, ids = [], [], {}
    pending = [(row, None, (number,)) for number, row in reversed(list(enumerate(children[None], 1)))]
    while pending:
        row, parent, outline = pending.pop()
        task_id = row["taskId"]
        if task_id in ids or row["isGroup"] != bool(children[task_id]):
            raise ExchangeError("unsupported_native_export_graph", 422)
        uid = len(tasks) + 1
        ids[task_id] = uid
        positions.append({"taskUniqueId": uid, "rowId": uid, "parentUniqueId": parent})
        tasks.append(_dated_task(row, uid, outline, week, every_day, holidays))
        pending.extend((child, uid, (*outline, number))
                       for number, child in reversed(list(enumerate(children[task_id], 1))))

    if not tasks or len(tasks) != len(rows):
        raise ExchangeError("unsupported_native_export_graph", 422)
    week_rows = [_weekday(day, week[(day - 2) % 7]) for day in range(1, 8)]
    if any(task["calendar"] == _DATE_CALENDAR for task in tasks):
        week_rows.extend({**_weekday(day, shifts), "calendar": _DATE_CALENDAR} for day in range(1, 8))
    return {
        "title": "Project schedule",
        "projectStart": min(task["schedule"]["start"] for task in tasks),
        "projectFinish": max(task["schedule"]["finish"] for task in tasks),
        "scheduleFromStart": True,
        "projectCalendar": _CALENDAR,
        "positions": positions,
        "model": {
            "statusDate": None, "tasks": tasks,
            "dependencies": _dated_dependencies(rows, ids, workday_minutes),
            "resources": [], "assignments": [],
            "weekdays": week_rows,
            "exceptions": [_exception(number, day) for number, day in
                           enumerate(sorted(day for day in holidays if week[day.weekday()]), 1)],
        },
    }, {str(uid): name for name, uid in ids.items()}


def _dated_task(row: dict, uid: int, outline: tuple[int, ...], week, every_day, holidays: set[date]) -> dict:
    if not row["start"] or not row["finish"]:
        raise ExchangeError("native_schedule_dates_incompatible", 422)
    start, finish = date.fromisoformat(row["start"]), date.fromisoformat(row["finish"])
    summary, milestone = row["isGroup"], row["isMilestone"]
    if finish < start or (milestone and (summary or start != finish)):
        raise ExchangeError("native_schedule_dates_incompatible", 422)

    # Manual leaves on nonworking endpoints need a calendar that keeps both dates.
    date_calendar = not summary and any(not week[day.weekday()] or day in holidays for day in (start, finish))
    working_week = every_day if date_calendar else week
    start_shifts = working_week[start.weekday()] or every_day[0]
    finish_shifts = working_week[finish.weekday()] or every_day[0]
    start_at = _timestamp(start, start_shifts[0][0])
    finish_at = start_at if milestone else _timestamp(finish, finish_shifts[-1][1])
    duration = 0 if milestone else _working_minutes(start, finish, working_week, set() if date_calendar else holidays)
    task = _task(uid, start_at, finish_at, duration)
    task.update(name=row["subject"], wbs=".".join(map(str, outline)), outlineLevel=len(outline),
                manual=True, summary=summary, milestone=milestone, calendar=_DATE_CALENDAR if date_calendar else None)
    if summary:
        task.update(type=None, effortDriven=None)
        task["constraint"]["type"] = None
    return task


def _dated_dependencies(rows: list[dict], ids: dict[str, int], workday_minutes: int) -> list[dict]:
    dependencies = []
    for row in rows:
        # Task Relation drives the Gantt. Task.depends_on also links children to their groups.
        for relation in row["relations"]:
            if not relation["active"]:
                continue
            predecessor = ids.get(relation["predecessor"])
            kind = _DEPENDENCY_TYPES.get((relation["type"] or "").split(" ", 1)[0])
            if not predecessor or kind is None:
                raise ExchangeError("unsupported_native_export_graph", 422)
            lag = relation["bufferDays"] * workday_minutes
            dependencies.append({"fromUniqueId": predecessor, "toUniqueId": ids[row["taskId"]],
                                 "type": kind, "lagMinutes": lag, "lagUnit": 7 if lag else 3})
    return dependencies


def validate_working_week(value: list[list[list[int]]]) -> list[list[list[int]]]:
    if not isinstance(value, list) or len(value) != 7 or not any(value):
        raise ExchangeError("invalid_working_week", 422)
    for shifts in value:
        if not isinstance(shifts, list) or len(shifts) > 2:
            raise ExchangeError("invalid_working_week", 422)
        finish = -1
        for pair in shifts:
            if (not isinstance(pair, list) or len(pair) != 2 or any(type(item) is not int for item in pair)
                    or not 0 <= pair[0] < pair[1] < 1440 or pair[0] <= finish):
                raise ExchangeError("invalid_working_week", 422)
            finish = pair[1]
    return value


def _ordered_chain(rows: list[dict]) -> list[dict]:
    if not rows or len({row["taskId"] for row in rows}) != len(rows):
        raise ExchangeError("unsupported_native_export_graph", 422)
    successors = {}
    for row in rows:
        planning = row["planning"]
        if (row["status"] != "Open" or row["isGroup"] or row["isMilestone"] or row["parentTaskId"] or row["dependsOn"]
                or any(planning[name] for name in ("actual_time", "act_start_date", "act_end_date", "progress"))):
            raise ExchangeError("unsupported_native_export_graph", 422)
        active = [relation for relation in row["relations"] if relation["active"]]
        predecessor = None
        if active:
            relation = active[0]
            if (len(active) != 1 or relation["type"] not in ("FS", "FS (Finish → Start)")
                    or relation["bufferDays"] != 0 or not relation["predecessor"]):
                raise ExchangeError("unsupported_native_export_graph", 422)
            predecessor = relation["predecessor"]
        if predecessor in successors:
            raise ExchangeError("unsupported_native_export_graph", 422)
        successors[predecessor] = row

    ordered = []
    next_row = successors.pop(None, None)
    while next_row is not None:
        ordered.append(next_row)
        next_row = successors.pop(next_row["taskId"], None)
    if len(ordered) != len(rows):
        raise ExchangeError("unsupported_native_export_graph", 422)
    return ordered


def _working_minutes(start: date, finish: date, week: list[list[list[int]]], holidays: set[date]) -> int:
    if finish < start:
        return 0
    days = [sum(end - begin for begin, end in shifts) for shifts in week]
    weeks, remainder = divmod((finish - start).days + 1, 7)
    return (weeks * sum(days) + sum(days[(start.weekday() + offset) % 7] for offset in range(remainder))
            - sum(days[day.weekday()] for day in holidays if start <= day <= finish))


def _timestamp(day: date, minute: int = 0) -> str:
    return datetime.combine(day, time(*divmod(minute, 60))).isoformat()


def _task(uid: int, start: str, finish: str, duration: int) -> dict:
    return {
        "uniqueId": uid, "name": f"Task {uid}", "wbs": str(uid), "outlineLevel": 1, "manual": False,
        "summary": False, "milestone": False, "type": 0, "effortDriven": False, "calendar": None,
        "schedule": {"start": start, "finish": finish, "durationMinutes": duration,
                     "critical": True, "totalSlackMinutes": 0, "freeSlackMinutes": 0},
        "baseline": {"start": None, "finish": None, "workMinutes": 0},
        "progress": {"workMinutes": 0, "actualWorkMinutes": 0, "percentComplete": 0, "percentWorkComplete": 0},
        "constraint": {"type": 0, "date": None, "deadline": None},
    }


def _weekday(day: int, shifts: list[list[int]]) -> dict:
    first, second = (shifts + [[None, None], [None, None]])[:2]
    return {"calendar": _CALENDAR, "day": day, "working": bool(shifts),
            "start1": first[0], "finish1": first[1], "start2": second[0], "finish2": second[1]}


def _exception(index: int, day: date) -> dict:
    return {"calendar": _CALENDAR, "name": f"Holiday {index}", "start": _timestamp(day), "finish": _timestamp(day),
            "type": 1, "occurrences": 1, "period": 0, "shifts": []}
