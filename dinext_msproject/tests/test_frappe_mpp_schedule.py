"""M06 references use native Task records without impersonating the schedule calculator."""

import base64
import json
import unittest
from uuid import uuid4

from dinext_msproject.exchange import ExchangeError
from dinext_msproject.tests.test_frappe_mpp_import import _existing_project_fixture
from dinext_msproject.tests.test_mpp_import import SOURCE
from dinext_msproject.tests.test_mpp_schedule import plan_with_additional_baseline, scheduled_plan

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeMppSchedule(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.api import mpp, profiles
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        self.project = _existing_project_fixture(make_project)
        self.api = mpp
        profile_id = uuid4().hex
        profiles.save_draft(profile_id, {"label": "Synthetic M06 reference", "projectType": None, "isDefault": False,
                                         "profile": {"schemaVersion": 1, "template": {"id": "initial-import", "version": 1},
                                                     "mappings": []}})
        checked = profiles.preview(profile_id)
        version = profiles.publish(profile_id, str(uuid4()), checked["previewToken"], checked["activeRevision"])
        self.assertIn("profileVersion", version, version)
        self.inputs = {"project_id": self.project.name, "source_name": "synthetic-m06.mpp",
                       "source_base64": base64.b64encode(SOURCE).decode(), "extraction": scheduled_plan(),
                       "profile_id": profile_id, "compatibility_confirmed": True, "schedule_projection": True}

    def confirm(self):
        preview = self.api.preview_import(**self.inputs)
        self.assertTrue(preview.get("canCommit"), preview)
        request = {**self.inputs, "preview_token": preview["previewToken"], "request_id": str(uuid4())}
        result = self.api.commit_import(**request)
        self.assertEqual(result.get("projectionMode"), "schedule_reference", result)
        self.assertEqual(self.api.commit_import(**request), result)
        return result

    def test_reference_preserves_minutes_and_does_not_override_a_later_desk_edit(self):
        self.assertFalse(self.api.preview_import(**{**self.inputs, "schedule_projection": False})["canCommit"])
        result = self.confirm()
        task = frappe.get_doc("Task", result["taskIds"]["11"])
        self.assertEqual(task.parent_task, result["taskIds"]["9"])
        self.assertEqual(str(task.exp_start_date), "2027-03-10")
        self.assertFalse(task.get("custom_relations"))
        revision = self.api.revision_schedule(self.project.name, result["scheduleRevisionId"], lock=True)
        self.assertEqual(revision["recalculated"]["model"]["dependencies"][0]["lagMinutes"], 120)
        self.assertEqual(revision["stored"]["model"]["exceptions"][0]["shifts"], [{"startMinute": 480, "finishMinute": 900}])
        self.assertNotIn("workerBindings", revision)
        task.exp_start_date = "2027-03-11"
        task.save()
        with self.assertRaisesRegex(ExchangeError, "schedule_projection_changed"):
            self.api.revision_schedule(self.project.name, result["scheduleRevisionId"], lock=True)
        self.assertEqual(str(frappe.get_doc("Task", task.name).exp_start_date), "2027-03-11")

    def test_zero_day_dependency_uses_native_relation_when_available(self):
        for phase in ("onOpen", "recalculated"):
            link = self.inputs["extraction"][phase]["model"]["dependencies"][0]
            link.update({"lagMinutes": 0, "lagUnit": 7})
        result = self.confirm()
        task = frappe.get_doc("Task", result["taskIds"]["11"])
        if frappe.get_meta("Task").has_field("custom_relations"):
            self.assertEqual(len(task.custom_relations), 1)
            self.assertEqual(task.custom_relations[0].predecessor, result["taskIds"]["10"])
            self.assertEqual(task.custom_relations[0].type.split()[0], "FS")
            self.assertEqual(task.custom_relations[0].buffer_days, 0)
        revision = self.api.revision_schedule(self.project.name, result["scheduleRevisionId"], lock=True)
        self.assertEqual(revision["recalculated"]["model"]["dependencies"][0]["lagUnit"], 7)

    def test_additional_baseline_confirmation_is_required_for_preview_and_commit(self):
        inputs = {**self.inputs, "extraction": plan_with_additional_baseline()}
        blocked = self.api.preview_import(**inputs)
        self.assertFalse(blocked["canCommit"], blocked)
        self.assertIsNone(blocked["previewToken"])

        checked = self.api.preview_import(**inputs, accept_additional_baseline_loss=True)
        self.assertTrue(checked["canCommit"], checked)
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)
        request = {**inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        self.assertEqual(self.api.commit_import(**request), {"code": "preview_changed"})
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)

        request["accept_additional_baseline_loss"] = True
        result = self.api.commit_import(**request)
        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(self.api.commit_import(**request), result)
        self.assertEqual(frappe.get_doc("File", result["sourceFileId"]).get_content(), SOURCE)
        report = frappe.db.get_value("MS Project Initial Import", {"project": self.project.name}, "review_json")
        self.assertIn("additional_baseline_in_source_only", {item["code"] for item in json.loads(report)["issues"]})
