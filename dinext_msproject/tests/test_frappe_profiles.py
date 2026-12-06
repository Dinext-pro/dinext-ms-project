"""Exercise the profile service on an isolated Frappe/ERPNext site."""

import unittest
from uuid import uuid4

from dinext_msproject.tests.test_profiles import draft, mapping

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    from unittest import TestCase as FrappeTestCase

    frappe = None


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeProfiles(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.api import profiles as api
        from dinext_msproject.tests.fixtures import make_project

        self.api = api
        frappe.set_user("Administrator")
        self.project = make_project()

    def save(self, profile_id=None, *, revision=None, project_type=None, default=False, column="pjTaskText8",
             purpose="managed-plan"):
        direction = "both" if purpose == "managed-plan" else "export"
        return self.api.save_draft(profile_id or uuid4().hex, {
            "label": "Календарный план",
            "projectType": project_type,
            "isDefault": default,
            "profile": draft(mapping(field="subject", column=column, direction=direction), template=purpose),
        }, revision)

    def publish(self, saved, request_id=None):
        checked = self.api.preview(saved["profileId"])
        self.assertEqual(checked["issues"], [])
        return self.api.publish(saved["profileId"], str(request_id or uuid4()), checked["previewToken"],
                                checked["activeRevision"])

    def test_explicit_and_two_levels_of_defaults(self):
        kind = frappe.get_doc({"doctype": "Project Type", "project_type": f"Kind-{uuid4().hex}"}).insert()
        general = self.save(default=True, purpose="contractor-export")
        typed = self.save(default=True, project_type=kind.name, purpose="contractor-export")
        manual = self.save(purpose="contractor-export")
        internal = self.save(purpose="internal-export")
        for saved in (general, typed, manual, internal):
            result = self.publish(saved)
            self.assertEqual(result.get("profileVersion"), 1, result)
        args = (self.project.name, "contractor-export")
        self.assertEqual(self.api.resolve(*args)["profileId"], general["profileId"])
        frappe.db.set_value("Project", self.project.name, "project_type", kind.name.lower())
        self.assertEqual(self.api.resolve(*args)["profileId"], typed["profileId"])
        self.assertEqual(self.api.resolve(*args, manual["profileId"])["profileId"], manual["profileId"])
        self.assertEqual(self.api.resolve(*args, internal["profileId"])["code"], "profile_not_available")
        duplicate = self.save(default=True, project_type=kind.name.lower(), purpose="contractor-export")
        self.assertEqual(duplicate["projectType"], kind.name)
        report = self.api.preview(duplicate["profileId"])
        self.assertEqual(report["issues"], [{"key": "", "code": "default_exists"}])
        self.assertIsNone(report["previewToken"])
        self.assertEqual(self.api.resolve(*args)["profileId"], typed["profileId"])

    def test_stale_draft_and_replay_of_publication(self):
        first = self.save()
        profile_id = first["profileId"]
        request_id = str(uuid4())
        first_preview = self.api.preview(profile_id)
        second = self.save(profile_id, revision=first["draftRevision"], column="pjTaskText12")
        self.assertEqual(self.save(profile_id, revision=first["draftRevision"])["code"], "draft_changed")
        self.assertEqual(self.api.publish(profile_id, request_id, first_preview["previewToken"])["code"],
                         "preview_changed")
        checked = self.api.preview(profile_id)
        self.assertEqual(checked["changes"][0]["after"]["target"]["field"], "pjTaskText12")
        published = self.api.publish(profile_id, request_id, checked["previewToken"])
        self.assertEqual(published["profileVersion"], 1)
        self.assertEqual(published, self.api.publish(profile_id, request_id, checked["previewToken"]))
        self.assertEqual(self.api.publish(profile_id, request_id, first_preview["previewToken"])["code"],
                         "request_id_reused")
        self.assertEqual(self.api.publish(profile_id, str(uuid4()), checked["previewToken"])["code"],
                         "active_profile_changed")
        history = self.api.get_profile(second["profileId"])["history"]
        self.assertEqual([(row["action"], row["profileVersion"]) for row in history], [("publish", 1)])

    def test_rollback_retains_versions_and_moves_activation_revision(self):
        first = self.save(default=True)
        v1 = self.publish(first)
        profile_id = first["profileId"]
        v2 = self.publish(self.save(profile_id, revision=first["draftRevision"], column="pjTaskText12", default=True))
        review = self.api.preview(profile_id, rollback_version=1)
        self.assertEqual(review["changes"][0]["before"]["target"]["field"], "pjTaskText12")
        result = self.api.rollback(profile_id, 1, str(uuid4()), review["previewToken"], v2["activeRevision"])
        self.assertEqual(result["profileHash"], v1["profileHash"])
        self.assertNotEqual(result["activeRevision"], v1["activeRevision"])
        state = self.api.get_profile(profile_id)
        self.assertEqual(state["profile"]["mappings"][0]["target"]["field"], "pjTaskText12")
        self.assertEqual(state["history"][1]["profileHash"], v2["profileHash"])
        self.assertEqual(state["history"][0]["action"], "rollback")
        self.assertEqual(self.api.resolve(self.project.name, "managed-plan")["profileHash"], v1["profileHash"])
        self.assertEqual(self.publish(state)["profileVersion"], 3)

    def test_sample_change_invalidates_preview_without_writing_tasks(self):
        task = frappe.get_doc({"doctype": "Task", "project": self.project.name, "subject": "Before"}).insert()
        saved = self.save()
        profile_id = saved["profileId"]
        checked = self.api.preview(profile_id, sample_project_id=self.project.name)
        self.assertEqual(checked["sample"]["taskCount"], 1)
        task.subject = "After"
        task.save()
        result = self.api.publish(profile_id, str(uuid4()), checked["previewToken"],
                                  sample_project_id=self.project.name)
        self.assertEqual(result["code"], "preview_changed")
        self.assertEqual(self.api.get_profile(profile_id)["history"], [])
        self.assertEqual(frappe.db.get_value("Task", task.name, "subject"), "After")

    def test_rebinding_validation_and_portable_package(self):
        profile_id = uuid4().hex
        payload = {"label": "Ported", "projectType": None, "isDefault": False,
                   "profile": draft(mapping(field="custom_other_site"))}
        saved = self.api.save_draft(profile_id, payload)
        self.assertEqual(self.api.export_draft(profile_id), payload["profile"])
        self.assertEqual(self.api.preview(profile_id)["issues"], [{"key": "task.zone", "code": "unknown_source"}])
        payload["profile"]["mappings"][0]["transform"] = {"id": "eval", "version": 1, "catalog": "catalog.zone"}
        result = self.api.save_draft(profile_id, payload, saved["draftRevision"])
        self.assertEqual(result["code"], "unsupported_transform")
        self.assertEqual(self.api.get_profile(profile_id)["draftRevision"], saved["draftRevision"])

    def test_publishes_bound_catalog_without_putting_site_bindings_in_portable_draft(self):
        doc = frappe.get_doc({"doctype": "Task Type", "name": f"MSP-{uuid4().hex}"}).insert()
        item = mapping(key="task.type", field="type")
        item["transform"] = {"id": "lookupByCode", "version": 1, "catalog": "catalog.taskType"}
        profile = draft(item)
        profile["rules"] = [{
            "id": "known-type", "field": "task.type", "operator": "oneOf", "version": 1,
            "severity": "block", "parameters": {"values": [doc.name]},
        }]
        payload = {"label": "Task type lookup", "projectType": None, "isDefault": False, "profile": profile,
                   "catalogBindings": {"catalog.taskType": {"doctype": "Task Type", "codeField": "name"}}}
        profile_id = uuid4().hex
        saved = self.api.save_draft(profile_id, payload)
        self.assertIn("catalogBindings", saved)
        self.assertEqual(self.api.export_draft(profile_id), profile)
        frappe.get_doc({"doctype": "Task", "subject": "Catalog test",
                        "project": self.project.name, "type": doc.name}).insert()
        sample = self.api.preview(profile_id, sample_project_id=self.project.name)["sample"]
        self.assertEqual(sample["catalogAndRuleChecks"], [])
        published = self.publish(saved)
        effective = self.api.resolve(self.project.name, "managed-plan", profile_id)
        self.assertEqual(effective["profileHash"], published["profileHash"])
        self.assertEqual(effective["profile"], profile)
        self.assertNotIn("catalogBindings", effective)
        catalog = effective["catalogs"]["catalog.taskType"]
        self.assertIn({"id": doc.name, "code": doc.name}, catalog["entries"])
        self.assertEqual(len(catalog["version"]), 64)
        self.assertEqual(len(effective["rulesVersion"]), 64)

        frappe.get_doc({"doctype": "Task Type", "name": f"MSP-{uuid4().hex}"}).insert()
        next_read = self.api.resolve(self.project.name, "managed-plan", profile_id)
        self.assertNotEqual(next_read["catalogs"]["catalog.taskType"]["version"], catalog["version"])
        self.assertEqual(next_read["profileHash"], published["profileHash"])

        profile["rules"][0]["parameters"]["values"] = ["Another type"]
        self.api.save_draft(profile_id, payload, saved["draftRevision"])
        sample = self.api.preview(profile_id, sample_project_id=self.project.name)["sample"]
        self.assertEqual(sample["catalogAndRuleChecks"], [{
            "key": "task.type", "ruleId": "known-type", "code": "value_not_allowed", "severity": "block", "taskCount": 1,
        }])

    def test_editor_publisher_and_reader_have_distinct_permissions(self):
        def user(role):
            return frappe.get_doc({
                "doctype": "User", "email": f"msp-profile-{uuid4().hex}@example.invalid",
                "first_name": "Synthetic profile tester", "send_welcome_email": 0,
                "roles": [{"role": "Projects User"}, {"role": role}],
            }).insert().name

        editor = user("MS Project Profile Editor")
        publisher = user("MS Project Profile Publisher")
        try:
            frappe.set_user(editor)
            saved = self.save()
            profile_id = saved["profileId"]
            checked = self.api.preview(profile_id)
            self.assertTrue(checked["previewToken"], checked)
            self.assertEqual(self.api.publish(profile_id, str(uuid4()), checked["previewToken"])["code"], "forbidden")
            self.assertFalse(frappe.has_permission("MS Project Profile", "write", user=editor))
            frappe.set_user(publisher)
            self.assertEqual(self.save()["code"], "forbidden")
            self.assertEqual(self.publish(saved)["profileVersion"], 1)
            frappe.set_user("Guest")
            self.assertEqual(self.api.get_profile(profile_id)["code"], "forbidden")
            self.assertEqual(self.api.resolve(self.project.name, "managed-plan", profile_id)["code"], "forbidden")
        finally:
            frappe.set_user("Administrator")

    def test_generic_document_updates_cannot_bypass_publication(self):
        from dinext_msproject.profile_service import ACTIVATION, PROFILE, VERSION

        saved = self.save()
        active = self.publish(saved)
        profile_id = active["profileId"]
        profile = frappe.get_doc(PROFILE, profile_id)
        profile.active_version = 99
        with self.assertRaises(frappe.PermissionError):
            profile.save()
        for doctype in (VERSION, ACTIVATION):
            record = frappe.get_doc(doctype, frappe.db.get_value(doctype, {"profile_id": profile_id}, "name"))
            record.profile_hash = "modified"
            with self.assertRaises(frappe.PermissionError):
                record.save()
        self.assertEqual(self.api.get_profile(profile_id)["activeVersion"], 1)
        self.assertEqual(self.api.get_profile(profile_id)["history"][0]["profileHash"], active["profileHash"])


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeCatalogActivity(FrappeTestCase):
    def test_disabling_a_standard_catalog_value_changes_the_snapshot(self):
        from dinext_msproject.exchange import ExchangeError
        from dinext_msproject.frappe_profile_fields import catalog_snapshot
        from dinext_msproject.rules import catalog_lookup

        sources = [("Role", "disabled", 0)]
        if frappe.db.exists("DocType", "Project Role"):
            sources.append(("Project Role", "enabled", 1))
        for doctype, activity_field, active_value in sources:
            with self.subTest(doctype=doctype):
                source = frappe.get_doc({
                    "doctype": doctype,
                    "role_name": f"MSP-C05-{uuid4().hex}",
                    activity_field: active_value,
                }).insert()
                binding = {"doctype": doctype, "codeField": "name"}
                original = catalog_snapshot(binding)
                self.assertEqual(catalog_lookup(original["entries"], source.name, import_to_dinext=True), source.name)

                frappe.db.set_value(doctype, source.name, activity_field, 1 - active_value)
                current = catalog_snapshot(binding)
                self.assertNotEqual(current["version"], original["version"])
                with self.assertRaisesRegex(ExchangeError, "unknown_catalog_value"):
                    catalog_lookup(current["entries"], source.name, import_to_dinext=True)
