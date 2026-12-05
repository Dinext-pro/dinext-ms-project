"""Use standard Project and Task records under the current Frappe session."""

import json
from collections.abc import Iterator
from contextlib import contextmanager

import frappe
from frappe.model import get_permitted_fields
from frappe.model.document import Document

from dinext_msproject.exchange import ExchangeError, Receipt, TaskRecord, TaskValue, _digest

PLAN_BINDING = "MS Project Plan Binding"
_RECEIPT = "MS Project Exchange Receipt"
_OPERATION = "MS Project Exchange Operation"
_TASK_LIMIT = 5000


def find_plan_binding(project_id: str, *, for_update: bool = False) -> str | None:
    return frappe.db.get_value(PLAN_BINDING, {"project": project_id}, "plan_id", for_update=for_update)


class FrappeExchangeStore:
    def __init__(self, *, plan_id: str | None = None) -> None:
        self.actor = frappe.session.user
        self.plan_id = plan_id
        self._editable: dict[str, Document] = {}
        self._writing = False

    def read_project(self, project_id: str, *, for_update: bool = False) -> Document:
        if not project_id or self.actor == "Guest":
            raise ExchangeError("forbidden", 403)
        try:
            project = frappe.get_doc("Project", project_id, for_update=for_update)
        except frappe.DoesNotExistError as error:
            frappe.clear_last_message()
            raise ExchangeError("forbidden", 403) from error
        if not project.has_permission("read"):
            raise ExchangeError("forbidden", 403)
        return project

    def authorize_project(self, project_id: str) -> None:
        self.read_project(project_id)

    def visible_tasks(self, project_id: str, *, task_ids: set[str] | None = None) -> list[TaskRecord]:
        if "subject" not in get_permitted_fields("Task", permission_type="read"):
            raise ExchangeError("task_title_not_readable", 403)
        filters: dict = {"project": project_id}
        if task_ids is not None:
            if not task_ids:
                return []
            filters["name"] = ("in", sorted(task_ids))
        try:
            rows = frappe.get_list(
                "Task",
                filters=filters,
                fields=["name", "subject", "modified"],
                order_by="name asc",
                page_length=_TASK_LIMIT + 1,
            )
        except frappe.PermissionError as error:
            frappe.clear_last_message()
            raise ExchangeError("task_title_not_readable", 403) from error
        if len(rows) > _TASK_LIMIT:
            raise ExchangeError("project_too_large", 422)
        return [TaskRecord(row.name, row.subject, str(row.modified)) for row in rows]

    def revision(self, project_id: str) -> str:
        # Read private row versions only for the digest. Authorization of exported
        # fields is handled by visible_tasks; each edit is checked again on its document.
        versions = frappe.db.get_values(
            "Task",
            filters={"project": project_id},
            fieldname=["name", "modified"],
            order_by="name asc",
            for_update=self._writing,
            limit=_TASK_LIMIT + 1,
        )
        if len(versions) > _TASK_LIMIT:
            raise ExchangeError("project_too_large", 422)
        return _digest([project_id, [(task, str(modified)) for task, modified in versions]])

    @contextmanager
    def write_scope(self, project_id: str) -> Iterator[None]:
        self.authorize_project(project_id)
        # Lock Task rows in revision() before native Task.save can lock Project.
        self._writing = True
        try:
            yield
        finally:
            self._writing = False

    def editable_task(self, project_id: str, task_id: str) -> TaskRecord:
        task = self._read_editable_task(project_id, task_id, for_update=True)
        self._editable[task_id] = task
        return TaskRecord(task.name, task.subject, str(task.modified))

    def editable_task_ids(self, project_id: str, tasks: list[TaskValue]) -> list[str]:
        editable = []
        for task in tasks:
            task_id = task["taskId"]
            try:
                self._read_editable_task(project_id, task_id, for_update=False)
            except ExchangeError as error:
                if error.code != "task_not_editable":
                    raise
            else:
                editable.append(task_id)
        return editable

    def _read_editable_task(self, project_id: str, task_id: str, *, for_update: bool) -> Document:
        try:
            task = frappe.get_doc("Task", task_id, for_update=for_update)
        except frappe.DoesNotExistError as error:
            frappe.clear_last_message()
            raise ExchangeError("task_not_editable", 403) from error
        if (
            task.project != project_id
            or not task.has_permission("read")
            or not task.has_permission("write")
        ):
            raise ExchangeError("task_not_editable", 403)
        subject = task.meta.get_field("subject")
        if not subject or subject.read_only or (
            subject.permlevel and (
                "subject" not in get_permitted_fields("Task", permission_type="read")
                or "subject" not in get_permitted_fields("Task", permission_type="write")
            )
        ):
            raise ExchangeError("task_not_editable", 403)
        return task

    def save_title(self, task: TaskRecord, title: str) -> None:
        document = self.editable_document(task)
        document.subject = title
        document.save()

    def editable_document(self, task: TaskRecord) -> Document:
        return self._editable[task.task_id]

    def _key(self, project_id: str, identifier: str) -> str:
        scope = [self.actor, project_id]
        if self.plan_id is not None:
            scope.append(self.plan_id)
        return _digest([*scope, identifier])

    def find_receipt(self, project_id: str, batch_id: str) -> tuple[str, Receipt] | None:
        # A waiter can have a consistent-read snapshot from before the first request committed.
        row = frappe.db.get_value(
            _RECEIPT,
            self._key(project_id, batch_id),
            ["fingerprint", "response_json"],
            as_dict=True,
            for_update=self._writing,
        )
        if row is None:
            return None
        return row.fingerprint, json.loads(row.response_json)

    def previously_applied(self, project_id: str, operation_ids: list[str]) -> bool:
        keys = [self._key(project_id, operation_id) for operation_id in operation_ids]
        return bool(frappe.db.get_value(_OPERATION, {"name": ["in", keys]}, for_update=True))

    def save_receipt(
        self, project_id: str, batch_id: str, fingerprint: str, response: Receipt, operation_ids: list[str]
    ) -> None:
        receipt_name = self._key(project_id, batch_id)
        frappe.get_doc({
            "doctype": _RECEIPT,
            "request_key": receipt_name,
            "fingerprint": fingerprint,
            "response_json": json.dumps(response, separators=(",", ":")),
        }).insert(ignore_permissions=True)
        for operation_id in operation_ids:
            frappe.get_doc({
                "doctype": _OPERATION,
                "operation_key": self._key(project_id, operation_id),
                "receipt": receipt_name,
            }).insert(ignore_permissions=True)
