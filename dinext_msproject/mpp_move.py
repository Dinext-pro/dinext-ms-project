"""Project a managed task move onto the stored and recalculated MPP trees."""

from collections import defaultdict
from dataclasses import dataclass

from dinext_msproject import mpp_import, mpp_schedule
from dinext_msproject.exchange import ExchangeError


@dataclass(frozen=True)
class Position:
    parent: int | None
    row: int
    level: int
    outline: str


@dataclass(frozen=True)
class Move:
    task: int
    previous_parent: int | None
    parent: int | None
    before: dict[int, Position]
    after: dict[int, Position]
    siblings: tuple[tuple[int, ...], ...]
    summaries: set[int]


def _outline(children: dict) -> dict[int, Position]:
    result = {}
    pending = [(uid, None, 1, str(index + 1)) for index, uid in reversed(list(enumerate(children[None])))]
    while pending:
        uid, parent, level, outline = pending.pop()
        result[uid] = Position(parent, len(result) + 1, level, outline)
        pending.extend((child, uid, level + 1, f"{outline}.{index + 1}")
                       for index, child in reversed(list(enumerate(children[uid]))))
    return result


def _ordered_tree(snapshot: dict) -> tuple[dict, dict[int, dict], dict, dict[int, Position]]:
    model, tasks, positions = mpp_import._model(snapshot)
    ordered = sorted(positions, key=lambda uid: positions[uid]["rowId"])
    children = defaultdict(list)
    for uid in ordered:
        children[positions[uid]["parentUniqueId"]].append(uid)
    layout = _outline(children)
    if list(layout) != ordered or any(
        tasks[uid]["outlineLevel"] != position.level for uid, position in layout.items()
    ):
        raise ExchangeError("move_schedule_unverified", 422)
    return model, tasks, children, layout


def prepare(schedule: dict, task_id: str, parent_id: str | None, before_id: str | None) -> Move:
    _, tasks, children, original = _ordered_tree(schedule["recalculated"])
    uid = {name: int(key) for key, name in schedule["taskIds"].items()}
    task, parent, before = (uid.get(name) for name in (task_id, parent_id, before_id))
    if task is None or any(name is not None and name not in uid for name in (parent_id, before_id)):
        raise ExchangeError("task_move_outside_schedule", 422)
    previous_parent = original[task].parent
    ancestors = set()
    node = parent
    while node is not None:
        if node == task:
            raise ExchangeError("task_move_cycle", 422)
        ancestors.add(node)
        node = original[node].parent
    if parent is not None and (
        not tasks[parent]["summary"] or not schedule["nativeProjection"]["tasks"][str(parent)]["isGroup"]
    ):
        raise ExchangeError("task_move_invalid_parent", 422)
    if before == task or (before is not None and original[before].parent != parent):
        raise ExchangeError("task_move_invalid_order", 422)

    children[previous_parent].remove(task)
    destination = children[parent]
    destination.insert(len(destination) if before is None else destination.index(before), task)
    final = _outline(children)
    if final == original:
        raise ExchangeError("task_move_unchanged", 422)
    siblings = (tuple(destination),)
    if previous_parent != parent:
        siblings += (tuple(children[previous_parent]),)
        node = previous_parent
        while node is not None:
            ancestors.add(node)
            node = original[node].parent
    else:
        ancestors.clear()
    return Move(task, previous_parent, parent, original, final, siblings, ancestors)


def apply(schedule: dict, move: Move, summary_changes: dict[str, dict],
          summary_progress: dict[str, dict]) -> dict[int, dict]:
    task_ids = schedule["taskIds"]
    allowed_summaries = {task_ids[str(uid)] for uid in move.summaries}
    if not (summary_changes.keys() | summary_progress.keys()) <= allowed_summaries:
        raise ExchangeError("move_schedule_unverified", 422)
    final_children = defaultdict(list)
    for uid, position in move.after.items():
        final_children[position.parent].append(uid)
    for phase in ("stored", "recalculated"):
        snapshot = schedule[phase]
        model, tasks, _, original = _ordered_tree(snapshot)
        if original != move.before:
            raise ExchangeError("move_schedule_unverified", 422)

        snapshot["positions"] = [
            {"taskUniqueId": uid, "rowId": position.row, "parentUniqueId": position.parent}
            for uid, position in move.after.items()
        ]
        model["tasks"] = [tasks[uid] for uid in move.after]
        for uid, task in tasks.items():
            position = move.after[uid]
            task["outlineLevel"] = position.level
            if task["wbs"] == original[uid].outline:
                task["wbs"] = position.outline
        if move.previous_parent != move.parent:
            for uid in {move.previous_parent, move.parent} - {None}:
                tasks[uid]["summary"] = bool(final_children[uid])

        for uid in move.summaries:
            task = tasks[uid]
            change = summary_changes.get(task_ids[str(uid)])
            if change is not None:
                if not task["summary"] or task["manual"]:
                    raise ExchangeError("move_schedule_unverified", 422)
                task["schedule"].update({key: change[key] for key in mpp_import._SCHEDULE})
                task["progress"]["percentComplete"] = change["percentComplete"]
        if summary_progress:
            _apply_summary_progress(tasks, model["assignments"], final_children, task_ids,
                                    move.after, summary_progress, verify=phase == "recalculated")
        _check_summary_bounds(tasks, final_children, move.summaries)
        _, rows, positions = mpp_import._model(snapshot)
        projected, _, issues = mpp_schedule.projection(
            snapshot, rows, positions, mpp_import._date,
            accept_manual_summary_projection=schedule.get("manualSummaryProjection") is True,
            allow_blank_manual_tasks=True,
        )
        if any(issue["severity"] == "block" for issue in issues):
            raise ExchangeError("move_schedule_unverified", 422)
    # The native day projection always follows the recalculated phase.
    return projected


def _apply_summary_progress(tasks: dict[int, dict], assignments: list[dict], children: dict,
                            task_ids: dict[str, str], positions: dict[int, Position],
                            updates: dict[str, dict], *, verify: bool) -> None:
    own_assignments = defaultdict(list)
    for row in assignments:
        own_assignments[row["taskUniqueId"]].append(row)
    for uid in reversed(positions):
        change = updates.get(task_ids[str(uid)])
        if change is None:
            continue
        task = tasks[uid]
        if not task["summary"] or task["manual"]:
            raise ExchangeError("move_schedule_unverified", 422)
        actual_dates = {"start": change["actualStart"], "finish": change["actualFinish"]}
        if verify:
            _verify_summary_progress(task, change, [tasks[child]["progress"] for child in children[uid]],
                                     own_assignments[uid])
        task["milestone"] = change["milestone"]
        task["progress"].update({field: change[field] for field in ("workMinutes", "actualWorkMinutes", "percentWorkComplete")})
        task["progress"]["actualDates"] = actual_dates


def _verify_summary_progress(task: dict, change: dict, child_progress: list[dict], own_assignments: list[dict]) -> None:
    work, actual = (
        sum(row[field] or 0 for row in child_progress + own_assignments)
        for field in ("workMinutes", "actualWorkMinutes")
    )
    percent = change["percentWorkComplete"]
    percent_matches = abs(percent * work - actual * 100) < work if work else percent in (0, task["progress"]["percentComplete"])
    if work != change["workMinutes"] or actual != change["actualWorkMinutes"] or not percent_matches:
        raise ExchangeError("move_schedule_unverified", 422)
    if own_assignments or any("actualDates" not in row for row in child_progress):
        return
    starts = [row["actualDates"]["start"] for row in child_progress if row["actualDates"]["start"] is not None]
    finishes = [row["actualDates"]["finish"] for row in child_progress if row["actualDates"]["finish"] is not None]
    expected_start = min(map(mpp_import._date, starts), default=None)
    expected_finish = max(map(mpp_import._date, finishes), default=None) if task["progress"]["percentComplete"] == 100 else None
    if (mpp_import._date(change["actualStart"]) != expected_start
            or mpp_import._date(change["actualFinish"]) != expected_finish):
        raise ExchangeError("move_schedule_unverified", 422)


def _check_summary_bounds(tasks: dict[int, dict], children: dict, summaries: set[int]) -> None:
    for uid in summaries:
        task = tasks[uid]
        if not task["summary"] or task["manual"]:
            continue
        start, finish = (mpp_import._date(task["schedule"][key]) for key in ("start", "finish"))
        starts = [mpp_import._date(tasks[child]["schedule"]["start"]) for child in children[uid]]
        finishes = [mpp_import._date(tasks[child]["schedule"]["finish"]) for child in children[uid]]
        minutes = task["schedule"]["durationMinutes"]
        if (not starts or None in starts or None in finishes or start != min(starts) or finish != max(finishes)
                or type(minutes) is not int or not 0 <= minutes * 60 <= (finish - start).total_seconds()):
            raise ExchangeError("move_schedule_unverified", 422)
