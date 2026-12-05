"""Use standard Project, Task and File records for the initial-import gate."""

import base64
import unittest
from contextlib import ExitStack
from functools import partial
from hashlib import sha256
from pathlib import Path
from unittest.mock import patch
from uuid import uuid4

from dinext_msproject.tests.test_mpp_import import SOURCE, extraction
from dinext_msproject.tests.test_mpp_schedule import scheduled_plan

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    from unittest import TestCase as FrappeTestCase

    frappe = None


def _skip_project_callback(callback, doc, *args, **kwargs):
    if doc.doctype != "Project":
        return callback(doc, *args, **kwargs)


def _existing_project_fixture(make_project):
    # API tests start from an existing Project. Keep native workflow validation, but
    # leave channel setup and approval notifications out of fixture creation.
    callbacks = frappe.get_doc_hooks()
    after_insert = set(callbacks.get("Project", {}).get("after_insert", []))
    after_insert.update(callbacks.get("*", {}).get("after_insert", []))
    fixture_callbacks = {
        "dinext_raven.document_channels.project.ensure_project_channel":
            "dinext_raven.document_channels.project.ensure_project_channel",
        "dinext_common.workflow_approval.lifecycle.after_source_insert":
            "dinext_common.workflow_approval.projections.create_round_projections",
    }
    with ExitStack() as fixture:
        for registered_hook, callback in fixture_callbacks.items():
            if registered_hook in after_insert:
                fixture.enter_context(patch(callback, new=partial(_skip_project_callback, frappe.get_attr(callback))))
        return make_project()


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeMppImport(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.api import mpp, profiles
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        self.project = _existing_project_fixture(make_project)
        self.api = mpp
        self.profiles = profiles
        self.profile_id = uuid4().hex
        self.profiles.save_draft(self.profile_id, {
            "label": "Synthetic initial import", "projectType": None, "isDefault": False,
            "profile": {"schemaVersion": 1, "template": {"id": "initial-import", "version": 1}, "mappings": []},
        })
        self.publish()
        self.inputs = {
            "project_id": self.project.name, "source_name": "synthetic-initial-import.mpp",
            "source_base64": base64.b64encode(SOURCE).decode(), "extraction": extraction(),
            "profile_id": self.profile_id, "compatibility_confirmed": True, "accept_default_dates": True,
        }

    def publish(self):
        check = self.profiles.preview(self.profile_id)
        result = self.profiles.publish(self.profile_id, str(uuid4()), check["previewToken"], check["activeRevision"])
        self.assertIn("profileVersion", result)

    def test_preview_has_no_writes_and_confirm_repeats_one_private_draft(self):
        unconfirmed = self.api.preview_import(**{**self.inputs, "accept_default_dates": False})
        default_dates = unconfirmed["targetDefaultDates"]
        if "dinext_project_tasks_gantt" in frappe.get_installed_apps():
            self.assertTrue(default_dates["start"], unconfirmed)
        if any(default_dates.values()):
            self.assertFalse(unconfirmed["canCommit"], unconfirmed)
            self.assertIsNone(unconfirmed["previewToken"])
            missing = next(issue for issue in unconfirmed["issues"] if issue["code"] == "default_dates_not_confirmed")
            self.assertEqual(missing["source"], {"start": None, "finish": None})
            self.assertEqual(missing["expected"], default_dates)
        checked = self.api.preview_import(**self.inputs)
        self.assertTrue(checked.get("canCommit"), checked)
        self.assertEqual(self.api.preview_import(**self.inputs)["previewToken"], checked["previewToken"])
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)
        self.assertEqual(frappe.db.count("MS Project Initial Import", {"project": self.project.name}), 0)

        outdated_defaults = {"start": "2000-01-01", "finish": "2000-01-02"}
        with patch.object(self.api, "_expected_task_dates", return_value=outdated_defaults):
            outdated = self.api.preview_import(**self.inputs)
        stale = {"preview_token": outdated["previewToken"], "request_id": str(uuid4()), **self.inputs}
        self.assertEqual(self.api.commit_import(**stale), {"code": "preview_changed"})
        with patch.object(self.api, "_expected_task_dates", return_value=outdated_defaults):
            self.assertEqual(self.api.commit_import(**stale), {"code": "native_task_changed"})
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)
        self.assertEqual(frappe.db.count("MS Project Initial Import", {"project": self.project.name}), 0)
        self.assertEqual(frappe.db.count("File", {"attached_to_doctype": "Project", "attached_to_name": self.project.name}), 0)

        request = {"preview_token": checked["previewToken"], "request_id": str(uuid4()), **self.inputs}
        if any(default_dates.values()):
            self.assertEqual(self.api.commit_import(**{**request, "accept_default_dates": False}), {"code": "preview_changed"})
        result = self.api.commit_import(**request)
        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(self.api.commit_import(**request), result)
        self.assertEqual(frappe.db.get_value("MS Project Initial Import", self.project.name, "project"), self.project.name)
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 1)
        task = frappe.get_doc("Task", result["taskIds"]["9"])
        self.assertEqual(task.subject, "Подготовка")
        self.assertEqual(str(task.exp_start_date) if task.exp_start_date else None, default_dates["start"])
        self.assertEqual(str(task.exp_end_date) if task.exp_end_date else None, default_dates["finish"])
        attachment = frappe.get_doc("File", result["sourceFileId"])
        self.assertEqual(attachment.get_content(), SOURCE)
        self.assertEqual((attachment.is_private, attachment.attached_to_name), (1, self.project.name))
        request["request_id"] = str(uuid4())
        self.assertEqual(self.api.commit_import(**request)["code"], "project_already_imported")

    def test_changed_profile_and_extraction_invalidate_the_same_preview(self):
        checked = self.api.preview_import(**self.inputs)
        self.assertTrue(checked.get("canCommit"), checked)
        request = {"preview_token": checked["previewToken"], "request_id": str(uuid4()), **self.inputs}
        changed = extraction()
        for phase in ("onOpen", "recalculated"):
            changed[phase]["model"]["tasks"][0]["name"] = "Название было изменено"
        self.assertEqual(self.api.commit_import(**{**request, "extraction": changed})["code"], "preview_changed")
        self.publish()
        self.assertEqual(self.api.commit_import(**request)["code"], "preview_changed")
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)

    def test_rolls_back_native_tasks_source_and_revision_after_receipt_insert_fails(self):
        from frappe.model.document import Document

        identifier = uuid4()
        source = SOURCE + identifier.bytes
        plan = scheduled_plan()
        plan["sourceSha256"] = sha256(source).hexdigest()
        inputs = {**self.inputs, "source_name": f"mpp-rollback-{identifier.hex}.mpp", "extraction": plan,
                  "source_base64": base64.b64encode(source).decode(), "schedule_projection": True}
        checked = self.api.preview_import(**inputs)
        self.assertTrue(checked["canCommit"], checked)
        request = {**inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        scope = {"project": self.project.name}
        attachment_scope = {"attached_to_doctype": "Project", "attached_to_name": self.project.name}
        saved_paths = []
        native_insert = Document.insert

        def fail_after_receipt_insert(doc, *args, **kwargs):
            inserted = native_insert(doc, *args, **kwargs)
            if doc.doctype == "MS Project Initial Import" and doc.project == self.project.name:
                self.assertEqual(frappe.db.count("Task", scope), 3)
                self.assertEqual(frappe.db.count("MS Project Schedule Revision", scope), 1)
                self.assertTrue(frappe.db.exists("MS Project Initial Import", doc.name))
                name = frappe.db.get_value("File", attachment_scope, "name")
                path = Path(frappe.get_doc("File", name).get_full_path())
                self.assertEqual(path.read_bytes(), source)
                saved_paths.append(path)
                raise frappe.ValidationError("Synthetic failure after the import receipt was inserted")
            return inserted

        with patch.object(Document, "insert", fail_after_receipt_insert):
            self.assertEqual(self.api.commit_import(**request), {"code": "native_import_validation_failed"})
        self.assertEqual(len(saved_paths), 1)
        self.assertFalse(saved_paths[0].exists())
        for doctype in ("Task", "MS Project Schedule Revision", "MS Project Initial Import"):
            self.assertEqual(frappe.db.count(doctype, scope), 0, doctype)
        self.assertEqual(frappe.db.count("File", attachment_scope), 0)

        result = self.api.commit_import(**request)
        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(self.api.commit_import(**request), result)
        self.assertEqual(frappe.db.count("Task", scope), 3)
        self.assertEqual(frappe.db.count("MS Project Schedule Revision", scope), 1)
        self.assertEqual(frappe.db.count("MS Project Initial Import", scope), 1)
        self.assertEqual(frappe.db.count("File", attachment_scope), 1)
        self.assertEqual(frappe.get_doc("File", result["sourceFileId"]).get_content(), source)

    def test_denies_guest_and_reports_nonempty_target_without_detail(self):
        import frappe.share

        checked = self.api.preview_import(**self.inputs)
        self.assertTrue(checked["canCommit"], checked)
        request = {**self.inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        frappe.set_user("Guest")
        try:
            self.assertEqual(self.api.preview_import(**self.inputs), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")
        reader = frappe.get_doc({"doctype": "User", "email": f"mpp-reader-{uuid4().hex}@example.invalid",
                                 "first_name": "Synthetic MPP reader", "send_welcome_email": 0}).insert()
        frappe.share.add("Project", self.project.name, user=reader.name, read=1)
        try:
            frappe.set_user(reader.name)
            target = frappe.get_doc("Project", self.project.name)
            self.assertTrue(target.has_permission("read"))
            self.assertFalse(target.has_permission("write"))
            self.assertEqual(self.api.commit_import(**request), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")

        task = frappe.get_doc({"doctype": "Task", "project": self.project.name, "subject": "Already here"}).insert()
        report = self.api.preview_import(**self.inputs)
        self.assertFalse(report.get("canCommit"), report)
        self.assertIsNone(report["previewToken"])
        self.assertIn("target_not_empty", {issue["code"] for issue in report["issues"]})
        result = self.api.commit_import(**request)
        self.assertIn(result.get("code"), ("preview_changed", "target_not_empty"), result)
        self.assertEqual(frappe.get_all("Task", filters={"project": self.project.name}, pluck="name"), [task.name])
        self.assertEqual(frappe.db.get_value("Task", task.name, "subject"), "Already here")
        self.assertFalse(frappe.db.exists("MS Project Initial Import", {"project": self.project.name}))

    def test_dinext_blank_draft_is_allowed_and_completed_target_is_protected(self):
        frappe.db.set_value("Project", self.project.name, {"is_active": "No", "status": ""})
        report = self.api.preview_import(**self.inputs)
        self.assertTrue(report.get("canCommit"), report)
        frappe.db.set_value("Project", self.project.name, "status", "Completed")
        report = self.api.preview_import(**self.inputs)
        self.assertFalse(report.get("canCommit"), report)
        self.assertIn("target_not_draft", {issue["code"] for issue in report["issues"]})
