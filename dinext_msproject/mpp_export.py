"""The allowlisted manifest accepted by the native draft writer."""

import json
from uuid import UUID, uuid5

from dinext_msproject.exchange import ExchangeError, _valid_line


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
