"""Exercise the new-project gate with native Project, Task, workflow and File hooks."""

import base64
import unittest
from hashlib import sha256
from pathlib import Path
from unittest.mock import patch
from uuid import uuid4

from dinext_msproject.tests.test_frappe_mpp_import import FrappeTestCase, _existing_project_fixture, frappe
from dinext_msproject.tests.test_mpp_import import SOURCE
from dinext_msproject.tests.test_mpp_schedule import scheduled_plan


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeMppNewProjectImport(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.api import mpp, profiles
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        self.api = mpp
        identifier = uuid4()
        self.name = f"New MPP draft {identifier}"
        self.source = SOURCE + identifier.bytes
        anchor = _existing_project_fixture(make_project)
        intent = {"projectName": self.name, "company": anchor.company}
        if anchor.project_type:
            intent["projectType"] = anchor.project_type
        if anchor.get("custom_payment_scheme"):
            intent["paymentScheme"] = anchor.custom_payment_scheme
        self.profile = uuid4().hex
        profiles.save_draft(self.profile, {
            "label": "Synthetic new Project import", "projectType": anchor.project_type or None, "isDefault": False,
            "profile": {"schemaVersion": 1, "template": {"id": "initial-import", "version": 1}, "mappings": []},
        })
        check = profiles.preview(self.profile)
        self.assertIn("profileVersion", profiles.publish(self.profile, str(uuid4()), check["previewToken"], check["activeRevision"]))
        plan = scheduled_plan()
        plan["sourceSha256"] = sha256(self.source).hexdigest()
        self.inputs = {"project_intent": intent, "source_name": f"new-draft-{identifier.hex}.mpp",
                       "source_base64": base64.b64encode(self.source).decode(), "extraction": plan,
                       "profile_id": self.profile, "compatibility_confirmed": True, "schedule_projection": True}

    def preview(self):
        report = self.api.preview_new_project_import(**self.inputs)
        self.assertTrue(report.get("canCommit"), report)
        return report

    def counts(self, project_id):
        scope = {"project": project_id}
        return {
            "Project": frappe.db.count("Project", {"project_name": self.name}),
            "Task": frappe.db.count("Task", scope),
            "File": frappe.db.count("File", {"attached_to_doctype": "Project", "attached_to_name": project_id}),
            "MS Project Schedule Revision": frappe.db.count("MS Project Schedule Revision", scope),
            "MS Project Initial Import": frappe.db.count("MS Project Initial Import", scope),
        }

    def test_new_preview_does_not_insert_and_confirm_replays_one_native_draft(self):
        from frappe.model.document import Document

        with patch.object(Document, "insert", side_effect=AssertionError("Preview attempted to insert a document")):
            checked = self.preview()
        self.assertIsNone(checked["projectId"])
        self.assertEqual(checked["target"]["kind"], "new")
        for field, value in self.inputs["project_intent"].items():
            self.assertEqual(checked["target"][field], value)
        self.assertEqual(self.preview()["previewToken"], checked["previewToken"])
        self.assertFalse(any(self.counts(self.name).values()))
        request = {**self.inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        changed = {**self.inputs["project_intent"], "projectName": self.name + " changed"}
        self.assertEqual(self.api.commit_new_project_import(**{**request, "project_intent": changed}), {"code": "preview_changed"})
        self.assertFalse(any(self.counts(self.name).values()))

        result = self.api.commit_new_project_import(**request)
        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(self.api.commit_new_project_import(**request), result)
        self.assertEqual(self.api.commit_new_project_import(**{**request, "project_intent": changed}), {"code": "request_id_reused"})
        self.assertEqual(self.api.commit_new_project_import(**{**request, "request_id": str(uuid4())}), {"code": "target_exists"})
        self.assertEqual(self.counts(result["projectId"]), {
            "Project": 1, "Task": 3, "File": 1, "MS Project Schedule Revision": 1, "MS Project Initial Import": 1,
        })
        project = frappe.get_doc("Project", result["projectId"])
        self.assertEqual((project.project_name, project.company, int(project.docstatus)), (self.name, checked["target"]["company"], 0))
        self.assertEqual(project.project_type or None, checked["target"]["projectType"])
        self.assertEqual(project.get("custom_payment_scheme") or None, checked["target"]["paymentScheme"])
        attachment = frappe.get_doc("File", result["sourceFileId"])
        self.assertEqual(attachment.get_content(), self.source)
        self.assertEqual(attachment.is_private, 1)

    def test_denies_unauthorized_creator_and_extra_target_fields(self):
        with_flags = {**self.inputs, "project_intent": {**self.inputs["project_intent"], "docstatus": 1}}
        self.assertEqual(self.api.preview_new_project_import(**with_flags), {"code": "invalid_project_intent"})
        checked = self.preview()
        request = {**self.inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        frappe.set_user("Guest")
        try:
            self.assertEqual(self.api.preview_new_project_import(**self.inputs), {"code": "forbidden"})
            self.assertEqual(self.api.commit_new_project_import(**request), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")
        self.assertFalse(any(self.counts(self.name).values()))

    def test_new_project_import_uses_the_confirmed_manual_summary_date(self):
        source_finish = "2027-03-10T16:00:00"
        for phase in ("onOpen", "recalculated"):
            summary = self.inputs["extraction"][phase]["model"]["tasks"][0]
            summary["manual"] = True
            summary["schedule"]["finish"] = source_finish

        blocked = self.api.preview_new_project_import(**self.inputs)
        self.assertFalse(blocked["canCommit"], blocked)
        self.assertIsNone(blocked["previewToken"])
        accepted = {**self.inputs, "accept_manual_summary_projection": True}
        checked = self.api.preview_new_project_import(**accepted)
        self.assertTrue(checked.get("canCommit"), checked)
        confirmation = {"preview_token": checked["previewToken"], "request_id": str(uuid4())}
        self.assertEqual(self.api.commit_new_project_import(**self.inputs, **confirmation), {"code": "preview_changed"})
        self.assertFalse(any(self.counts(self.name).values()))

        result = self.api.commit_new_project_import(**accepted, **confirmation)
        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(self.api.commit_new_project_import(**accepted, **confirmation), result)
        parent = frappe.get_doc("Task", result["taskIds"]["9"])
        self.assertEqual(str(parent.exp_end_date), "2027-03-11")
        revision = self.api.revision_schedule(result["projectId"], result["scheduleRevisionId"])
        self.assertEqual(revision["stored"]["model"]["tasks"][0]["schedule"]["finish"], source_finish)

    def test_project_type_select_does_not_bypass_native_project_restrictions(self):
        roles = ("Dinext_Project_Manager", "Projects User")
        allowed_type = self.inputs["project_intent"].get("projectType")
        if not allowed_type or not all(frappe.db.exists("Role", {"name": role, "disabled": 0}) for role in roles):
            self.skipTest("requires the scoped Dinext Project manager fixture")
        excluded = frappe.get_doc({"doctype": "Project Type", "project_type": f"M03 excluded {uuid4()}"}).insert().name
        actor = frappe.get_doc({"doctype": "User", "email": f"mpp-project-manager-{uuid4().hex}@example.invalid",
                                "first_name": "Synthetic M03 manager", "user_type": "System User", "send_welcome_email": 0,
                                "roles": [{"role": role} for role in roles]}).insert().name
        frappe.get_doc({"doctype": "User Permission", "user": actor, "allow": "Project Type", "for_value": allowed_type,
                        "apply_to_all_doctypes": 0, "applicable_for": "Project"}).insert()
        try:
            frappe.set_user(actor)
            self.assertTrue(frappe.has_permission("Project", "create"))
            self.assertTrue(frappe.get_doc("Project Type", excluded).has_permission("select"))
            changed = {**self.inputs["project_intent"], "projectType": excluded}
            result = self.api.preview_new_project_import(**{**self.inputs, "project_intent": changed})
            self.assertEqual(result, {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")
        self.assertFalse(any(self.counts(self.name).values()))

    def test_replay_requires_current_scope_for_each_task_and_source(self):
        roles = ("Projects Manager", "Projects User", "Dinext_Project_Manager")
        if not all(frappe.db.exists("Role", {"name": role, "disabled": 0}) for role in roles):
            self.skipTest("requires the scoped Dinext Project manager fixture")
        actor = frappe.get_doc({"doctype": "User", "email": f"mpp-replay-manager-{uuid4().hex}@example.invalid",
                                "first_name": "Synthetic M03 replay manager", "user_type": "System User", "send_welcome_email": 0,
                                "roles": [{"role": role} for role in roles]}).insert().name
        try:
            frappe.set_user(actor)
            checked = self.preview()
            request = {**self.inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
            result = self.api.commit_new_project_import(**request)
            self.assertEqual(result.get("status"), "draft", result)
            self.assertEqual(self.api.commit_new_project_import(**request), result)
            project_id = result["projectId"]
            source_id = result["sourceFileId"]
            kept_task = result["taskIds"]["9"]
            self.assertTrue(frappe.get_doc("Project", project_id).has_permission("write"))
            self.assertTrue(frappe.has_permission("Task", "create"))

            def deny_record_read(native_permission, record_name):
                def has_permission(doc, permission="read", **kwargs):
                    if doc.name == record_name and permission == "read":
                        frappe.msgprint(f"Cannot read synthetic record {record_name}")
                        return False
                    return native_permission(doc, permission, **kwargs)
                return has_permission

            for doctype, name in (("Task", result["taskIds"]["10"]), ("File", source_id)):
                controller = type(frappe.get_doc(doctype, name))
                with self.subTest(denied_read=doctype), patch.object(
                    controller, "has_permission", deny_record_read(controller.has_permission, name)
                ):
                    self.assertFalse(frappe.get_doc(doctype, name).has_permission("read"))
                    frappe.clear_messages()
                    self.assertEqual(self.api.commit_new_project_import(**request), {"code": "forbidden"})
                    self.assertFalse(frappe.get_message_log())

            native_list = frappe.get_list
            excluded = result["taskIds"]["10"]

            def restrict_task_list(doctype, *args, **kwargs):
                rows = native_list(doctype, *args, **kwargs)
                if doctype == "Task" and (kwargs.get("filters") or {}).get("project") == project_id:
                    return [row for row in rows if row.name != excluded]
                return rows

            with self.subTest("a task is absent from the permission-filtered project list"), patch.object(
                frappe, "get_list", restrict_task_list
            ):
                self.assertEqual(self.api.commit_new_project_import(**request), {"code": "forbidden"})

            native_exists = frappe.db.exists

            def read_before_commit(doctype, *args, **kwargs):
                if doctype == "MS Project Initial Import":
                    return None
                return native_exists(doctype, *args, **kwargs)

            with self.subTest("the transaction snapshot predates the receipt"), patch.object(
                frappe.db, "exists", read_before_commit
            ):
                self.assertEqual(self.api.commit_new_project_import(**request), {"code": "import_busy"})

            frappe.set_user("Administrator")
            frappe.db.set_value("File", source_id, {"attached_to_doctype": "Task", "attached_to_name": kept_task})
            frappe.set_user(actor)
            self.assertTrue(frappe.get_doc("File", source_id).has_permission("read"))
            with self.subTest("the still-readable file no longer belongs to the Project"):
                self.assertEqual(self.api.commit_new_project_import(**request), {"code": "forbidden"})
            frappe.set_user("Administrator")
            frappe.db.set_value("File", source_id, {"attached_to_doctype": "Project", "attached_to_name": project_id})
            frappe.set_user(actor)
            self.assertEqual(self.api.commit_new_project_import(**request), result)
            self.assertEqual(self.counts(project_id), {
                "Project": 1, "Task": 3, "File": 1, "MS Project Schedule Revision": 1, "MS Project Initial Import": 1,
            })
        finally:
            frappe.set_user("Administrator")

    def test_project_and_workflow_hooks_roll_back_with_the_real_file_and_receipt(self):
        from frappe.model.document import Document

        checked = self.preview()
        request = {**self.inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        insert = Document.insert
        saved = []

        def fail_after_receipt(doc, *args, **kwargs):
            inserted = insert(doc, *args, **kwargs)
            if doc.doctype == "MS Project Initial Import":
                self.assertEqual(self.counts(doc.project), {
                    "Project": 1, "Task": 3, "File": 1, "MS Project Schedule Revision": 1, "MS Project Initial Import": 1,
                })
                file_id = frappe.db.get_value("File", {"attached_to_doctype": "Project", "attached_to_name": doc.project}, "name")
                path = Path(frappe.get_doc("File", file_id).get_full_path())
                self.assertEqual(path.read_bytes(), self.source)
                saved.append((doc.project, path))
                frappe.db.after_commit.add(lambda: self.fail("callback from the failed Project reached commit"))
                raise frappe.ValidationError("Synthetic fault after the real import receipt was inserted")
            return inserted

        with patch.object(Document, "insert", fail_after_receipt):
            self.assertEqual(self.api.commit_new_project_import(**request), {"code": "native_import_validation_failed"})
        self.assertEqual(len(saved), 1)
        project_id, path = saved[0]
        self.assertFalse(path.exists())
        self.assertFalse(any(self.counts(project_id).values()))
        if "dinext_raven" in frappe.get_installed_apps():
            self.assertFalse(frappe.db.exists("Raven Channel", {"linked_doctype": "Project", "linked_document": project_id}))
        self.assertFalse(frappe.db.exists("Workflow Action", {"reference_doctype": "Project", "reference_name": project_id}))
        frappe.db.after_commit.run()
