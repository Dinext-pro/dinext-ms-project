"""Run on an isolated Frappe/ERPNext site through bench run-tests."""

import unittest
from uuid import uuid4

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    from unittest import TestCase as FrappeTestCase

    frappe = None


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeExchange(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        self.project = make_project()
        self.task = frappe.get_doc({
            "doctype": "Task", "project": self.project.name, "subject": "Исходная работа"
        }).insert()

    def test_snapshot_save_retry_and_native_version_change(self):
        from dinext_msproject.api.v1 import apply_batch, receipt, snapshot

        before = snapshot(self.project.name)
        self.assertEqual([item["taskId"] for item in before["tasks"]], [self.task.name])
        operation = {
            "schemaVersion": 1,
            "baseRevision": before["revision"],
            "batchId": str(uuid4()),
            "operations": [{
                "opId": str(uuid4()),
                "taskId": self.task.name,
                "expectedVersion": before["tasks"][0]["version"],
                "title": "Новое название",
            }],
        }
        result = apply_batch(self.project.name, operation)
        self.assertEqual(result["applied"], 1)
        self.assertEqual(result, receipt(self.project.name, operation["batchId"]))
        self.assertEqual(result, apply_batch(self.project.name, operation))
        task = frappe.get_doc("Task", self.task.name)
        self.assertEqual(task.subject, "Новое название")
        task.subject = "Правка обычного Desk"
        task.save()
        self.assertEqual(apply_batch(self.project.name, operation), result)
        operation["batchId"] = str(uuid4())
        operation["operations"][0]["opId"] = str(uuid4())
        self.assertEqual(apply_batch(self.project.name, operation)["code"], "stale_revision")
        self.assertEqual(frappe.db.get_value("Task", task.name, "subject"), "Правка обычного Desk")

    def test_only_an_exact_legacy_retry_can_succeed_after_managed_binding(self):
        from dinext_msproject.api.managed import bind
        from dinext_msproject.api.v1 import apply_batch, receipt, snapshot

        before = snapshot(self.project.name)
        accepted = {
            "schemaVersion": 1,
            "baseRevision": before["revision"],
            "batchId": str(uuid4()),
            "operations": [{
                "opId": str(uuid4()), "taskId": self.task.name,
                "expectedVersion": before["tasks"][0]["version"], "title": "Accepted before binding",
            }],
        }
        first = apply_batch(self.project.name, accepted)
        self.assertEqual(first["applied"], 1)
        self.assertIn("planId", bind(self.project.name))
        self.assertEqual(apply_batch(self.project.name, accepted), first)
        self.assertEqual(receipt(self.project.name, accepted["batchId"]), first)
        current = snapshot(self.project.name)
        changed = {**accepted, "baseRevision": current["revision"], "operations": [{
            **accepted["operations"][0], "expectedVersion": current["tasks"][0]["version"], "title": "Rejected",
        }]}
        self.assertEqual(apply_batch(self.project.name, changed), {"code": "batch_id_reused"})
        new_batch = {**changed, "batchId": str(uuid4()),
                     "operations": [{**changed["operations"][0], "opId": str(uuid4())}]}
        self.assertEqual(apply_batch(self.project.name, new_batch), {"code": "managed_context_required"})
        self.assertEqual(receipt(self.project.name, new_batch["batchId"]), {"code": "receipt_missing"})
        self.assertEqual(snapshot(self.project.name), current)

    def test_guest_cannot_read_project_or_distinguish_missing_identifier(self):
        from dinext_msproject.api.v1 import snapshot

        frappe.set_user("Guest")
        try:
            self.assertEqual(snapshot(self.project.name), {"code": "forbidden"})
            self.assertEqual(snapshot("nonexistent"), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")

    def test_profile_preview_resolves_only_current_site_metadata(self):
        from dinext_msproject.api.v1 import preview_profile

        profile = {
            "schemaVersion": 1,
            "template": {"id": "managed-plan", "version": 1},
            "mappings": [{
                "key": "task.title",
                "source": {"doctype": "Task", "field": "subject"},
                "target": {"entity": "Task", "field": "pjTaskText8"},
                "direction": "both",
            }],
        }
        self.assertIsNotNone(preview_profile(profile)["profileHash"])
        profile["mappings"][0]["source"]["field"] = "another_site_only"
        self.assertEqual(preview_profile(profile)["issues"], [{"key": "task.title", "code": "unknown_source"}])
        frappe.set_user("Guest")
        try:
            self.assertEqual(preview_profile(profile), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")

    def test_native_write_share_allows_rename_at_public_field_permission_level(self):
        import frappe.share

        from dinext_msproject.api.v1 import apply_batch, snapshot

        original = snapshot(self.project.name)["tasks"][0]
        user = frappe.get_doc({
            "doctype": "User",
            "email": f"msp-share-{uuid4().hex}@example.invalid",
            "first_name": "MPP synthetic reader",
            "send_welcome_email": 0,
        }).insert()
        frappe.share.add("Project", self.project.name, user=user.name, read=1, write=1, notify=0)
        frappe.share.add("Task", self.task.name, user=user.name, read=1, write=1, notify=0)
        frappe.set_user(user.name)
        try:
            base = snapshot(self.project.name)
            # Native list visibility can be narrower than document-level sharing.
            visible = frappe.get_list("Task", filters={"project": self.project.name}, pluck="name", order_by="name asc")
            self.assertEqual([task["taskId"] for task in base["tasks"]], visible)
            shared = frappe.get_doc("Task", self.task.name)
            self.assertTrue(shared.has_permission("read"))
            self.assertTrue(shared.has_permission("write"))
            result = apply_batch(self.project.name, {
                "schemaVersion": 1,
                "baseRevision": base["revision"],
                "batchId": str(uuid4()),
                "operations": [{
                    "opId": str(uuid4()), "taskId": self.task.name,
                    "expectedVersion": original["version"], "title": "Разрешённая правка",
                }],
            })
            self.assertEqual(result.get("applied"), 1, result)
            self.assertEqual(frappe.get_doc("Task", self.task.name).subject, "Разрешённая правка")
        finally:
            frappe.set_user("Administrator")
