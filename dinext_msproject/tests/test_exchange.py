import copy
import unittest
from contextlib import contextmanager
from unittest.mock import patch
from uuid import UUID

from dinext_msproject.exchange import ExchangeError, TaskRecord, apply_batch, receipt, snapshot

BATCH = str(UUID(int=3))
OP_FIRST = str(UUID(int=4))
OP_SECOND = str(UUID(int=5))


class Store:
    def __init__(self):
        self.actor = "manager"
        self.grants = {"manager": {"P-1"}, "reader": {"P-1"}}
        self.tasks = {
            "T-1": ("P-1", TaskRecord("T-1", "Исходное имя", "v1")),
            "T-2": ("P-1", TaskRecord("T-2", "Уже готово", "v1")),
            "T-3": ("P-2", TaskRecord("T-3", "Чужая задача", "v1")),
        }
        self.locked = False
        self.receipts = {}
        self.operation_ids = set()
        self.save_count = 0

    def authorize_project(self, project_id):
        if project_id not in self.grants.get(self.actor, set()):
            raise ExchangeError("forbidden", 403)

    def visible_tasks(self, project_id):
        return [record for scope, record in self.tasks.values() if scope == project_id]

    def revision(self, project_id):
        versions = [
            f"{record.task_id}={record.version}"
            for scope, record in self.tasks.values()
            if scope == project_id
        ]
        return ",".join(sorted(versions))

    def editable_task(self, project_id, task_id, fields):
        assert self.locked
        scoped = self.tasks.get(task_id)
        if self.actor == "reader" or not scoped or scoped[0] != project_id:
            raise ExchangeError("task_not_editable", 403)
        return scoped[1]

    @contextmanager
    def write_scope(self, project_id):
        self.authorize_project(project_id)
        before = copy.deepcopy((self.tasks, self.receipts, self.operation_ids, self.save_count))
        self.locked = True
        try:
            yield
        except Exception:
            self.tasks, self.receipts, self.operation_ids, self.save_count = before
            raise
        finally:
            self.locked = False

    def save_task(self, record, changes):
        assert self.locked
        self.save_count += 1
        self.tasks[record.task_id] = (
            self.tasks[record.task_id][0], TaskRecord(record.task_id, changes.get("title", record.title),
                                                     f"updated-{self.save_count}", changes.get("typeId", record.type_id))
        )

    def find_receipt(self, project_id, batch_id):
        return self.receipts.get((self.actor, project_id, batch_id))

    def previously_applied(self, project_id, operation_ids):
        return any((self.actor, project_id, oid) in self.operation_ids for oid in operation_ids)

    def save_receipt(self, project_id, batch_id, fingerprint, response, operation_ids):
        assert self.locked
        self.receipts[self.actor, project_id, batch_id] = fingerprint, response
        self.operation_ids.update((self.actor, project_id, oid) for oid in operation_ids)


def change(task_id="T-1", title="Новый этап", version="v1", op_id=OP_FIRST):
    return {"opId": op_id, "taskId": task_id, "expectedVersion": version, "title": title}


class ExchangeTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.base = snapshot(self.store, "P-1")["revision"]
        self.batch = {"schemaVersion": 1, "baseRevision": self.base, "batchId": BATCH, "operations": [change()]}

    def apply(self):
        return apply_batch(self.store, "P-1", self.batch)

    def assert_error(self, code, status):
        with self.assertRaises(ExchangeError) as error:
            self.apply()
        self.assertEqual((error.exception.code, error.exception.status), (code, status))

    def test_snapshot_projects_only_authorized_tasks(self):
        result = snapshot(self.store, "P-1")
        self.assertEqual(result["schemaVersion"], 1)
        self.assertEqual([task["taskId"] for task in result["tasks"]], ["T-1", "T-2"])
        self.assertNotIn("Чужая задача", str(result))

    def test_snapshot_denies_unknown_and_unavailable_projects(self):
        for project_id in ("P-2", "missing"):
            with self.subTest(project_id=project_id), self.assertRaises(ExchangeError) as error:
                snapshot(self.store, project_id)
            self.assertEqual(error.exception.status, 403)

    def test_apply_and_retry_returns_original_receipt_even_with_old_base(self):
        applied = self.apply()
        self.assertEqual(self.store.tasks["T-1"][1].title, "Новый этап")
        self.assertNotEqual(applied["revision"], self.base)
        self.assertEqual(applied, self.apply())
        self.assertEqual(applied, receipt(self.store, "P-1", BATCH))
        self.assertEqual(self.store.save_count, 1)

    def test_receipt_replay_does_not_require_a_current_revision(self):
        applied = self.apply()
        with patch.object(self.store, "revision", side_effect=ExchangeError("project_too_large", 422)):
            self.assertEqual(self.apply(), applied)

    def test_replay_with_other_content_conflicts(self):
        self.apply()
        self.batch["operations"][0]["title"] = "Другое имя"
        self.assert_error("batch_id_reused", 409)
        self.assertEqual(self.store.save_count, 1)

    def test_receipt_is_not_visible_to_another_user(self):
        self.apply()
        self.store.actor = "reader"
        self.assertIsNone(receipt(self.store, "P-1", BATCH))

    def test_receipt_access_is_revoked_with_project_access(self):
        self.apply()
        self.store.grants["manager"] = set()
        with self.assertRaises(ExchangeError) as error:
            receipt(self.store, "P-1", BATCH)
        self.assertEqual(error.exception.status, 403)

    def test_ordinary_change_since_snapshot_does_not_get_overwritten(self):
        self.store.tasks["T-1"] = "P-1", TaskRecord("T-1", "Правка Desk", "v2")
        self.assert_error("stale_revision", 409)
        self.assertEqual(self.store.tasks["T-1"][1].title, "Правка Desk")

    def test_version_changes_between_snapshot_and_task_lock(self):
        self.batch["operations"][0]["expectedVersion"] = "outdated"
        self.assert_error("stale_task", 409)
        self.assertEqual(self.store.save_count, 0)

    def test_second_unauthorized_task_blocks_the_entire_batch(self):
        self.batch["operations"].append(change("T-3", op_id=OP_SECOND))
        self.assert_error("task_not_editable", 403)
        self.assertEqual(self.store.save_count, 0)
        self.assertIsNone(receipt(self.store, "P-1", BATCH))

    def test_read_permission_is_not_write_permission(self):
        self.store.actor = "reader"
        self.assert_error("task_not_editable", 403)

    def test_all_titles_validated_before_any_write(self):
        for invalid in ("", " ", "a" * 141, [], "Новая\nстрока", "\ud800"):
            with self.subTest(invalid=invalid):
                self.batch["operations"] = [change(), change("T-2", invalid, op_id=OP_SECOND)]
                self.assert_error("invalid_title", 422)
                self.assertEqual(self.store.save_count, 0)

    def test_cannot_widen_exchange_by_sending_other_fields(self):
        self.batch["operations"][0]["status"] = "Completed"
        self.assert_error("invalid_operation", 422)

    def test_same_operation_in_another_batch_is_rejected(self):
        published = self.apply()
        self.batch["baseRevision"] = published["revision"]
        self.batch["batchId"] = str(UUID(int=17))
        self.batch["operations"][0]["expectedVersion"] = "updated-1"
        self.assert_error("operation_already_applied", 409)
        self.assertEqual(self.store.save_count, 1)

    def test_new_schema_version_requires_an_update(self):
        self.batch["schemaVersion"] = 2
        self.assert_error("schema_unsupported", 409)
