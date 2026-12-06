"""Versioned exchange of the task fields enabled in this API revision."""

import hashlib
import json
from collections.abc import Callable, Collection
from contextlib import AbstractContextManager
from dataclasses import dataclass
from typing import NotRequired, Protocol, TypedDict, TypeGuard
from uuid import UUID

SCHEMA_VERSION = 1
MAX_OPERATIONS = 100
TITLE_LENGTH = 140


class ExchangeError(ValueError):
    def __init__(self, code: str, status: int):
        super().__init__(code)
        self.code = code
        self.status = status


@dataclass(frozen=True)
class TaskRecord:
    task_id: str
    title: str
    version: str
    type_id: str | None = None
    creation: str | None = None


class TaskValue(TypedDict):
    taskId: str
    title: str
    version: str
    creation: NotRequired[str]


class Snapshot(TypedDict):
    schemaVersion: int
    projectId: str
    revision: str
    tasks: list[TaskValue]


class DeletedTask(TypedDict):
    taskId: str
    creation: str
    previousVersion: str


class CreatedTask(TypedDict):
    taskId: str
    creation: str
    version: str
    clientTaskId: str
    taskUid: int


class SavedAssignment(TypedDict):
    assignmentId: str
    version: str
    assignmentUid: int
    taskUid: int
    resourceUid: int
    start: str
    finish: str
    dateFrom: str
    dateTo: str
    workMinutes: int


class _ReceiptProof(TypedDict, total=False):
    requestSha256: str
    deletion: DeletedTask
    createdTask: CreatedTask
    assignment: SavedAssignment
    scheduleRevisionId: str


class Receipt(_ReceiptProof):
    batchId: str
    revision: str
    applied: int


class TaskChanges(TypedDict, total=False):
    title: str
    typeId: str | None


class ExchangeStore(Protocol):
    """Adapter supplies a current revision inside the request's write scope."""

    def authorize_project(self, project_id: str) -> None: ...
    def visible_tasks(self, project_id: str) -> list[TaskRecord]: ...
    def revision(self, project_id: str) -> str: ...
    def write_scope(self, project_id: str) -> AbstractContextManager[None]: ...
    def editable_task(self, project_id: str, task_id: str, fields: Collection[str]) -> TaskRecord: ...
    def save_task(self, task: TaskRecord, changes: TaskChanges) -> None: ...
    def find_receipt(self, project_id: str, batch_id: str) -> tuple[str, Receipt] | None: ...
    def previously_applied(self, project_id: str, operation_ids: list[str]) -> bool: ...

    def save_receipt(
        self, project_id: str, batch_id: str, fingerprint: str, response: Receipt, operation_ids: list[str]
    ) -> None: ...


@dataclass(frozen=True)
class TaskUpdate:
    op_id: str
    task_id: str
    expected_version: str
    changes: TaskChanges


@dataclass(frozen=True)
class Batch:
    batch_id: str
    base_revision: str
    operations: list[TaskUpdate]


def _digest(value: object) -> str:
    encoded = json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False)
    return hashlib.sha256(encoded.encode("utf-8")).hexdigest()


def _valid_line(value: object) -> TypeGuard[str]:
    return (
        isinstance(value, str)
        and 1 <= len(value) <= TITLE_LENGTH
        and bool(value.strip())
        and not any(character in "\r\n\x00" or "\ud800" <= character <= "\udfff" for character in value)
    )


def _identifier(value: object, error_code: str) -> str:
    if not _valid_line(value):
        raise ExchangeError(error_code, 422)
    return value


def _uuid(value: object) -> str:
    try:
        if isinstance(value, str) and value == str(UUID(value)):
            return value
    except ValueError:
        pass
    raise ExchangeError("invalid_id", 422)


def _batch(payload: dict, *, allow_task_type: bool) -> Batch:
    if not isinstance(payload, dict) or set(payload) != {"schemaVersion", "baseRevision", "batchId", "operations"}:
        raise ExchangeError("invalid_batch", 422)
    if type(payload["schemaVersion"]) is not int or payload["schemaVersion"] != SCHEMA_VERSION:
        raise ExchangeError("schema_unsupported", 409)
    raw_operations = payload["operations"]
    if not isinstance(raw_operations, list) or not 1 <= len(raw_operations) <= MAX_OPERATIONS:
        raise ExchangeError("invalid_batch_size", 422)
    required = {"taskId", "expectedVersion", "opId"}
    editable = {"title", "typeId"} if allow_task_type else {"title"}
    operations: list[TaskUpdate] = []
    task_ids: set[str] = set()
    op_ids: set[str] = set()
    for item in raw_operations:
        if not isinstance(item, dict) or not required <= item.keys() or not item.keys() - required:
            raise ExchangeError("invalid_operation", 422)
        if item.keys() - required - editable:
            raise ExchangeError("invalid_operation", 422)
        task_id = _identifier(item["taskId"], "invalid_task_id")
        op_id = _uuid(item["opId"])
        if task_id in task_ids or op_id in op_ids:
            raise ExchangeError("duplicate_operation", 422)
        task_ids.add(task_id)
        op_ids.add(op_id)
        changes: TaskChanges = {}
        if "title" in item:
            changes["title"] = _identifier(item["title"], "invalid_title")
        if "typeId" in item:
            type_id = item["typeId"]
            changes["typeId"] = None if type_id is None else _identifier(type_id, "invalid_task_type")
        operations.append(TaskUpdate(op_id, task_id, _identifier(item["expectedVersion"], "invalid_task_version"), changes))
    return Batch(_uuid(payload["batchId"]), _identifier(payload["baseRevision"], "invalid_revision"), operations)


def snapshot(store: ExchangeStore, project_id: str, *, include_creation: bool = False) -> Snapshot:
    store.authorize_project(project_id)
    revision = store.revision(project_id)
    tasks: list[TaskValue] = []
    for task in sorted(store.visible_tasks(project_id), key=lambda task: task.task_id):
        value: TaskValue = {"taskId": task.task_id, "title": task.title, "version": task.version}
        if include_creation and task.creation is not None:
            value["creation"] = task.creation
        tasks.append(value)
    if store.revision(project_id) != revision:
        raise ExchangeError("stale_snapshot", 409)
    return {
        "schemaVersion": SCHEMA_VERSION,
        "projectId": project_id,
        "revision": revision,
        "tasks": tasks,
    }


def apply_batch(
    store: ExchangeStore, project_id: str, payload: dict, *, context: dict | None = None,
    validate: Callable[[list[tuple[TaskRecord, TaskChanges]]], None] | None = None,
    allow_task_type: bool = False,
) -> Receipt:
    store.authorize_project(project_id)
    batch = _batch(payload, allow_task_type=allow_task_type)
    fingerprint = _digest(payload if context is None else {**payload, **context})
    if previous := _matched_receipt(store, project_id, batch.batch_id, fingerprint):
        return previous
    with store.write_scope(project_id):
        current_revision = store.revision(project_id)
        if previous := _matched_receipt(store, project_id, batch.batch_id, fingerprint):
            return previous
        op_ids = [item.op_id for item in batch.operations]
        if store.previously_applied(project_id, op_ids):
            raise ExchangeError("operation_already_applied", 409)
        if current_revision != batch.base_revision:
            raise ExchangeError("stale_revision", 409)
        pending = []
        for item in sorted(batch.operations, key=lambda op: op.task_id):
            task = store.editable_task(project_id, item.task_id, item.changes.keys())
            if task.version != item.expected_version:
                raise ExchangeError("stale_task", 409)
            pending.append((task, item.changes))
        if validate is not None:
            validate(pending)
        for task, changes in pending:
            if updated := changed_task_fields(task, changes):
                store.save_task(task, updated)
        response: Receipt = {
            "batchId": batch.batch_id,
            "revision": store.revision(project_id),
            "applied": len(batch.operations),
        }
        if context is not None and "requestSha256" in context:
            response["requestSha256"] = context["requestSha256"]
        store.save_receipt(project_id, batch.batch_id, fingerprint, response, op_ids)
        return response


def changed_task_fields(task: TaskRecord, requested: TaskChanges) -> TaskChanges:
    updated: TaskChanges = {}
    if "title" in requested and requested["title"] != task.title:
        updated["title"] = requested["title"]
    if "typeId" in requested and requested["typeId"] != task.type_id:
        updated["typeId"] = requested["typeId"]
    return updated


def _matched_receipt(store: ExchangeStore, project_id: str, batch_id: str, fingerprint: str) -> Receipt | None:
    previous = store.find_receipt(project_id, batch_id)
    if previous is None:
        return None
    previous_fingerprint, response = previous
    if previous_fingerprint != fingerprint:
        raise ExchangeError("batch_id_reused", 409)
    return response


def receipt(store: ExchangeStore, project_id: str, batch_id: str) -> Receipt | None:
    store.authorize_project(project_id)
    previous = store.find_receipt(project_id, _uuid(batch_id))
    return previous[1] if previous else None
