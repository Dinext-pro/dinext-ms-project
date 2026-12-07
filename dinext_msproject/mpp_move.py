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
        tasks[parent]["milestone"] or not schedule["nativeProjection"]["tasks"][str(parent)]["isGroup"]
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


def apply(schedule: dict, move: Move, summary_changes: dict[str, dict]) -> dict[int, dict]:
    task_ids = schedule["taskIds"]
    if not summary_changes.keys() <= {task_ids[str(uid)] for uid in move.summaries}:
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
