"""Review and commit the opt-in Task Text8 catalog binding."""

import base64
import unittest
from hashlib import sha256
from uuid import uuid4

from dinext_msproject import mpp_import
from dinext_msproject.exchange import ExchangeError
from dinext_msproject.tests.test_mpp_import import SOURCE, effective_profile, extraction

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    from unittest import TestCase as FrappeTestCase

    frappe = None


def profile_definition(allowed_code, column="pjTaskText8"):
    return {
        "schemaVersion": 1,
        "template": {"id": "initial-import", "version": 1},
        "mappings": [{
            "key": "task.workType", "source": {"doctype": "Task", "field": "type"},
            "target": {"entity": "Task", "field": column}, "direction": "import",
            "transform": {"id": "lookupByCode", "version": 1, "catalog": "catalog.workType"},
        }],
        "rules": [{"id": "allow-work-type", "field": "task.workType", "operator": "oneOf", "version": 1,
                   "severity": "block", "parameters": {"values": [allowed_code]}}],
    }


def text8_extraction(saved, recalculated=None):
    plan = extraction()
    plan["reader"]["edition"] = 2019
    plan["taskText8"] = {"onOpen": {"9": saved}, "recalculated": {"9": saved if recalculated is None else recalculated}}
    return plan


def text_slot_extraction(column, value):
    plan = text8_extraction(value)
    plan["taskText"] = {"column": column, **plan.pop("taskText8")}
    return plan


class TestMppProfileImport(unittest.TestCase):
    def setUp(self):
        self.profile = {
            **effective_profile(), "profile": profile_definition("Зона А"),
            "catalogs": {"catalog.workType": {
                "version": "3" * 64,
                "entries": [{"id": "type-a", "code": "Зона А"}, {"id": "type-b", "code": "Зона Б"}],
            }},
        }

    def review(self, plan, **options):
        return mpp_import.review(plan, self.profile, {}, compatibility_confirmed=True, **options)

    def test_mapped_catalog_code_becomes_the_native_link(self):
        report, tasks = self.review(text8_extraction("Зона А"))

        self.assertEqual(report["issues"], [])
        self.assertEqual(report["tasks"][0]["customValues"], {"task.workType": "Зона А"})
        self.assertEqual(tasks, {9: {"subject": "Подготовка", "type": "type-a"}})

    def test_configured_text12_uses_the_same_logical_value_and_native_link(self):
        self.profile["profile"] = profile_definition("Зона А", "pjTaskText12")
        report, tasks = self.review(text_slot_extraction("pjTaskText12", "Зона А"))

        self.assertEqual(report["issues"], [])
        self.assertEqual(report["tasks"][0]["customValues"], {"task.workType": "Зона А"})
        self.assertEqual(tasks[9]["type"], "type-a")

    def test_catalog_value_cannot_cross_from_text12_to_a_text8_profile(self):
        report, tasks = self.review(text_slot_extraction("pjTaskText12", "Зона А"))

        self.assertEqual([(issue["code"], issue["field"], issue["source"], issue["expected"]) for issue in report["issues"]],
                         [("profile_text_slot_mismatch", "task.workType", "pjTaskText12", "pjTaskText8")])
        self.assertNotIn("type", tasks[9])

    def test_legacy_text8_is_only_evidence_for_text8(self):
        self.profile["profile"] = profile_definition("Зона А", "pjTaskText12")
        report, tasks = self.review(text8_extraction("Зона А"))

        self.assertEqual([(issue["code"], issue["source"], issue["expected"]) for issue in report["issues"]],
                         [("profile_text_slot_mismatch", "pjTaskText8", "pjTaskText12")])
        self.assertNotIn("type", tasks[9])

    def test_out_of_range_or_conflicting_text_evidence_is_rejected(self):
        out_of_range = text_slot_extraction("pjTaskText31", "Зона А")
        conflicting = text8_extraction("Зона А")
        conflicting["taskText"] = text_slot_extraction("pjTaskText12", "Зона Б")["taskText"]
        for plan in (out_of_range, conflicting):
            with self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
                self.review(plan)

    def test_unknown_catalog_value_blocks_by_uid_and_logical_key(self):
        report, tasks = self.review(text8_extraction("Закрытый код"))

        self.assertEqual([(issue["code"], issue["severity"], issue["object"], issue["field"])
                          for issue in report["issues"]], [
            ("unknown_catalog_value", "block", {"type": "task", "id": 9}, "task.workType"),
        ])
        self.assertNotIn("Закрытый код", repr(report))
        self.assertNotIn("type", tasks[9])

    def test_existing_catalog_value_can_still_violate_the_published_rule(self):
        report, tasks = self.review(text8_extraction("Зона Б"))

        self.assertEqual([(issue["code"], issue["severity"], issue["field"], issue["ruleId"]) for issue in report["issues"]],
                         [("value_not_allowed", "block", "task.workType", "allow-work-type")])
        self.assertNotIn("type", tasks[9])

    def test_absent_column_is_distinct_from_an_explicit_clear(self):
        report, tasks = self.review(extraction())
        self.assertEqual([(issue["code"], issue["field"]) for issue in report["issues"]],
                         [("profile_fields_not_extracted", "task.workType")])
        self.assertNotIn("type", tasks[9])

        report, tasks = self.review(text8_extraction(""))
        self.assertEqual(report["issues"], [])
        self.assertEqual(report["tasks"][0]["customValues"], {"task.workType": None})
        self.assertIsNone(tasks[9]["type"])

    def test_calculation_cannot_change_imported_catalog_value(self):
        report, tasks = self.review(text8_extraction("Зона А", "Зона Б"))

        self.assertEqual([(issue["code"], issue["field"]) for issue in report["issues"]],
                         [("source_profile_value_changed", "task.workType")])
        self.assertNotIn("type", tasks[9])

    def test_partial_capture_is_not_an_explicit_clear(self):
        plan = text8_extraction("Зона А")
        plan["taskText8"]["recalculated"].clear()
        with self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
            self.review(plan)

    def test_schedule_projection_cannot_retain_private_import_capture(self):
        from dinext_msproject.tests.test_mpp_schedule import scheduled_plan

        plan = scheduled_plan()
        plan["reader"]["edition"] = 2019
        codes = {str(task["uniqueId"]): "Зона А" for task in plan["onOpen"]["model"]["tasks"]}
        plan["taskText8"] = {"onOpen": codes, "recalculated": codes}
        report, tasks = self.review(plan, schedule_projection=True)

        self.assertIn(("profile_fields_not_extracted", "block"),
                      [(issue["code"], issue["severity"]) for issue in report["issues"]])
        self.assertTrue(all("type" not in task for task in tasks.values()))

    def test_text8_capture_from_an_unaccepted_edition_does_not_enable_import(self):
        plan = text8_extraction("Зона А")
        plan["reader"]["edition"] = 2021

        report, tasks = self.review(plan)

        self.assertEqual([(issue["code"], issue["severity"]) for issue in report["issues"]],
                         [("profile_text8_reader_unsupported", "block")])
        self.assertNotIn("type", tasks[9])


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeMppProfileImport(FrappeTestCase):
    def test_confirm_records_allowed_text8_as_the_native_task_type(self):
        from dinext_msproject.api import mpp, profiles
        from dinext_msproject.tests.fixtures import make_project
        from dinext_msproject.tests.test_frappe_mpp_import import _existing_project_fixture

        frappe.set_user("Administrator")
        project = _existing_project_fixture(make_project)
        unique = uuid4()
        task_type = frappe.get_doc({"doctype": "Task Type", "name": f"MSP-TEXT8-{unique.hex}"}).insert()
        profile_id = f"msp-text8-{unique.hex}"
        profiles.save_draft(profile_id, {
            "label": "Synthetic Text8 import", "projectType": None, "isDefault": False,
            "profile": profile_definition(task_type.name),
            "catalogBindings": {"catalog.workType": {"doctype": "Task Type", "codeField": "name"}},
        })
        profile = profiles.preview(profile_id)
        published = profiles.publish(profile_id, str(uuid4()), profile["previewToken"], profile["activeRevision"])
        self.assertEqual(published.get("profileVersion"), 1, published)
        source = SOURCE + unique.bytes
        plan = text8_extraction(task_type.name)
        plan["sourceSha256"] = sha256(source).hexdigest()
        request = {"project_id": project.name, "source_name": "synthetic-text8-import.mpp",
                   "source_base64": base64.b64encode(source).decode("ascii"), "extraction": plan,
                   "profile_id": profile_id, "compatibility_confirmed": True, "accept_default_dates": True}
        checked = mpp.preview_import(**request)
        self.assertTrue(checked.get("canCommit"), checked)
        self.assertEqual(checked["tasks"][0]["customValues"], {"task.workType": task_type.name})
        self.assertEqual(frappe.db.count("Task", {"project": project.name}), 0)

        confirmation = {**request, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        result = mpp.commit_import(**confirmation)

        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(mpp.commit_import(**confirmation), result)
        task = frappe.get_doc("Task", result["taskIds"]["9"])
        self.assertEqual((task.project, task.type, task.docstatus), (project.name, task_type.name, 0))
        self.assertEqual(frappe.db.count("Task", {"project": project.name}), 1)
