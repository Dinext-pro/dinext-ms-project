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
