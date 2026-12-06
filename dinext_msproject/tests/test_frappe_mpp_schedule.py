"""M06 references use native Task records without impersonating the schedule calculator."""

import base64
import json
import unittest
from unittest.mock import patch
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

    def _create_managed_leaf(self):
        from dinext_msproject.api import managed, managed_creation
        from dinext_msproject.tests.test_managed_plan import TestManagedPlan

        project_id = self.project.name
        plan_id = managed.bind(project_id)["planId"]
        profile_id, _ = TestManagedPlan().publish_title_profile(allow_creation=True)
        plan = managed.plan_snapshot(project_id, plan_id, profile_id)
        profile = plan["effectiveProfile"]
        intent = {
            "batchId": str(uuid4()), "planId": plan_id, "clientTaskId": str(uuid4()),
            "siteId": plan["siteId"], "userId": plan["userId"], "taskUid": 99,
            "profileId": profile_id, "profileVersion": profile["profileVersion"], "profileHash": profile["profileHash"],
            "baseRevision": plan["snapshot"]["revision"], "title": "Synthetic revision boundary leaf",
        }
        preview = managed_creation.preview_task_creation(project_id, intent)
        self.assertIn("previewToken", preview, preview)
        command = json.dumps({"intent": intent, **preview})
        result = managed_creation.apply_task_creation(project_id, command)
        self.assertIn("createdTask", result, result)
        self.assertEqual(managed_creation.apply_task_creation(project_id, command), result)
        return result

    def test_managed_creation_retains_the_old_schedule_and_publishes_a_new_revision(self):
        from dinext_msproject.frappe_schedule import SCHEDULE_REVISION
        from dinext_msproject.mpp_export import contractor_schedule_manifest, schedule_manifest

        for phase in ("onOpen", "recalculated"):
            summary = self.inputs["extraction"][phase]["model"]["tasks"][0]
            summary.update(wbs="2", effortDriven=None)
            summary["constraint"]["type"] = None
        initial = self.confirm()
        project_id, old_id = self.project.name, initial["scheduleRevisionId"]
        before = self.api.revision_schedule(project_id, old_id)
        created = self._create_managed_leaf()
        self.assertEqual(frappe.db.count(SCHEDULE_REVISION, {"project": project_id}), 2)
        revision_id = frappe.db.get_value(SCHEDULE_REVISION, {"project": project_id, "source_revision": created["revision"]})
        current = self.api.revision_schedule(project_id, revision_id, lock=True)
        self.assertNotEqual(revision_id, old_id)
        self.assertNotEqual(current["scheduleHash"], before["scheduleHash"])
        self.assertEqual(current["sourceSha256"], before["sourceSha256"])
        self.assertEqual(current["derivedFromScheduleRevisionId"], old_id)
        self.assertEqual(current["taskIds"].pop("99"), created["createdTask"]["taskId"])
        self.assertEqual(current["taskIds"], before["taskIds"])
        for phase in ("stored", "recalculated"):
            snapshot = current[phase]
            self.assertEqual(snapshot["positions"][-1], {"taskUniqueId": 99, "rowId": 4, "parentUniqueId": None})
            leaf = snapshot["model"]["tasks"][-1]
            self.assertTrue(leaf["manual"])
            self.assertEqual(leaf["wbs"], "3")
            self.assertEqual(leaf["name"], "Synthetic revision boundary leaf")
            self.assertEqual(leaf["schedule"], dict.fromkeys(leaf["schedule"]))
            self.assertEqual({**snapshot, "positions": snapshot["positions"][:-1],
                              "model": {**snapshot["model"], "tasks": snapshot["model"]["tasks"][:-1]}}, before[phase])
        self.assertIn("Synthetic revision boundary leaf", schedule_manifest(revision_id, current["recalculated"]))
        self.assertNotIn("Synthetic revision boundary leaf", contractor_schedule_manifest(revision_id, current["recalculated"]))
        self.assertEqual(self.api.revision_schedule(project_id, old_id, frozen_export=True), before)

    def test_managed_creation_leaves_a_stale_desk_schedule_unavailable(self):
        from dinext_msproject.frappe_schedule import SCHEDULE_REVISION

        initial = self.confirm()
        task = frappe.get_doc("Task", initial["taskIds"]["11"])
        task.exp_start_date = "2027-03-11"
        task.save()
        self._create_managed_leaf()
        self.assertEqual(frappe.db.count(SCHEDULE_REVISION, {"project": self.project.name}), 1)
        with self.assertRaisesRegex(ExchangeError, "schedule_projection_changed"):
            self.api.revision_schedule(self.project.name, initial["scheduleRevisionId"])

    def test_internal_export_selects_derived_revision_and_keeps_import_warnings(self):
        from dinext_msproject.api import mpp_export
        from dinext_msproject.tests.test_mpp_export import TestFrappeContractorScheduleExport, signed_output

        self.inputs.update(extraction=plan_with_additional_baseline(), accept_additional_baseline_loss=True)
        for phase in ("onOpen", "recalculated"):
            summary = self.inputs["extraction"][phase]["model"]["tasks"][0]
            summary["effortDriven"] = summary["constraint"]["type"] = None
        initial = self.confirm()
        project_id = self.project.name
        export = TestFrappeContractorScheduleExport()
        profile_id = export.publish_profile("internal-export")
        verifier, key, config = export.verifier(purpose="internal")
        with patch.dict(frappe.conf, config):
            archived = mpp_export.start_internal_schedule_export(
                project_id, str(uuid4()), initial["scheduleRevisionId"], initial["sourceRevision"], profile_id,
            )
            self.assertIn("exportId", archived, archived)
            created = self._create_managed_leaf()
            revision = export.export_context(project_id)["revision"]
            self.assertIsNotNone(revision)
            self.assertEqual(revision["sourceRevision"], created["revision"])
            self.assertNotEqual(revision["id"], archived["scheduleRevisionId"])
            ready = mpp_export.start_internal_schedule_export(
                project_id, str(uuid4()), revision["id"], revision["sourceRevision"], profile_id,
            )
            self.assertIn("exportId", ready, ready)
            self.assertNotIn("manifest", ready)
            try:
                frappe.set_user(verifier)
                for job, task_count in ((archived, 3), (ready, 4)):
                    export_id = job["exportId"]
                    worker = mpp_export.load_internal_export_manifest(export_id)
                    self.assertEqual(worker.get("manifestSha256"), job["manifestSha256"], worker)
                    manifest = json.loads(worker["manifest"])
                    self.assertEqual(len(manifest["snapshot"]["model"]["tasks"]), task_count)
                    output = signed_output(worker["manifest"], key, internal=True)
                    result = mpp_export.finish_internal_export(export_id, **output)
                    self.assertEqual(result.get("state"), "ready", result)
            finally:
                frappe.set_user("Administrator")
            for job in (archived, ready):
                report = mpp_export.download_internal_export(job["exportId"], "report").json
                self.assertEqual(report["warnings"], ["additional_baseline_in_source_only"])
                self.assertEqual(report["scheduleRevisionId"], job["scheduleRevisionId"])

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

    def test_manual_summary_confirmation_is_bound_to_the_existing_project_preview(self):
        source_finish = "2027-03-10T16:00:00"
        for phase in ("onOpen", "recalculated"):
            summary = self.inputs["extraction"][phase]["model"]["tasks"][0]
            summary["manual"] = True
            summary["schedule"]["finish"] = source_finish

        blocked = self.api.preview_import(**self.inputs)
        self.assertFalse(blocked["canCommit"], blocked)
        self.assertIsNone(blocked["previewToken"])
        accepted = {**self.inputs, "accept_manual_summary_projection": True}
        checked = self.api.preview_import(**accepted)
        self.assertTrue(checked.get("canCommit"), checked)
        confirmation = {"preview_token": checked["previewToken"], "request_id": str(uuid4())}
        self.assertEqual(self.api.commit_import(**self.inputs, **confirmation), {"code": "preview_changed"})
        self.assertFalse(frappe.db.exists("Task", {"project": self.project.name}))

        result = self.api.commit_import(**accepted, **confirmation)
        self.assertEqual(result.get("projectionMode"), "schedule_reference", result)
        parent = frappe.get_doc("Task", result["taskIds"]["9"])
        self.assertEqual(str(parent.exp_end_date), "2027-03-11")
        self.assertEqual(frappe.db.get_value("Task", result["taskIds"]["11"], "parent_task"), parent.name)
        revision = self.api.revision_schedule(self.project.name, result["scheduleRevisionId"])
        self.assertTrue(revision["manualSummaryProjection"])
        self.assertEqual(revision["stored"]["model"]["tasks"][0]["schedule"]["finish"], source_finish)
        self.assertEqual(revision["recalculated"]["model"]["dependencies"][0]["lagMinutes"], 120)
        self.assertEqual(revision["recalculated"]["model"]["exceptions"][0]["shifts"],
                         [{"startMinute": 480, "finishMinute": 900}])
        self.assertEqual(self.api.commit_import(**accepted, **confirmation), result)

    def test_actual_dates_remain_in_revision_without_posting_native_progress(self):
        actual_dates = {"start": "2027-03-09T09:17:00", "finish": "2027-03-10T10:43:00"}
        progress = {"workMinutes": 480, "actualWorkMinutes": 480, "percentComplete": 100,
                    "percentWorkComplete": 100, "actualDates": actual_dates}
        for phase in ("onOpen", "recalculated"):
            self.inputs["extraction"][phase]["model"]["tasks"][1]["progress"] = progress

        result = self.confirm()
        revision = self.api.revision_schedule(self.project.name, result["scheduleRevisionId"])
        for phase in ("stored", "recalculated"):
            self.assertEqual(revision[phase]["model"]["tasks"][1]["progress"], progress)
        task = frappe.get_doc("Task", result["taskIds"]["10"])
        self.assertEqual(task.status, "Open")
        for field in ("act_start_date", "act_end_date", "progress", "actual_time"):
            self.assertFalse(task.get(field), field)
        for doctype in ("Timesheet Detail", "GL Entry"):
            self.assertFalse(frappe.db.exists(doctype, {"project": self.project.name}), doctype)

    def _resource_workers(self):
        marker = uuid4().hex
        users = [frappe.get_doc({"doctype": "User", "email": f"mpp-worker-{index}-{marker}@example.invalid",
                                 "first_name": f"Synthetic MPP Worker {index} {marker}", "send_welcome_email": 0}).insert()
                 for index in (1, 2)]
        group = frappe.get_doc({"doctype": "User Group", "name": f"Synthetic MPP Workers {marker}",
                               "user_group_members": [{"user": user.name} for user in users]}).insert()
        holiday_list = frappe.get_doc({"doctype": "Holiday List", "holiday_list_name": f"Synthetic MPP {marker}",
                                      "from_date": "2027-01-01", "to_date": "2027-12-31"}).insert()
        working_hours = frappe.get_doc({"doctype": "Working Hours On Date", "hod_from_date": "2027-01-01",
                                        "hod_to_date": "2027-12-31"}).insert()
        template = frappe.get_doc({"doctype": "Timesheet Template", "ttsubject": f"Synthetic MPP {marker}",
                                    "tt_working_hours_on_date": working_hours.name, "ttreporting_period": "Недельный",
                                    "hours_on_date": 8, "minimum_hours": 0, "maximum_hours": 8, "working_days": 1,
                                    "doctype_for_timesheet": [{"dtdoctype": "Task"}]}).insert()
        return [frappe.get_doc({"doctype": "Worker", "wuser": user.name, "wuser_group": group.name,
                                "wtimesheet_template": template.name, "wholiday_list": holiday_list.name,
                                "wvalid_from": "2027-01-01"}).insert() for user in users]

    def test_resolves_duplicate_source_labels_by_worker_id_and_keeps_external_work_in_revision(self):
        if not frappe.db.exists("DocType", "Worker"):
            self.skipTest("requires the native Dinext Worker DocType")
        first, second = self._resource_workers()
        source_names = {31: "Synthetic operator", 32: "Synthetic operator", 33: "Synthetic external planner"}
        assigned = [(41, 10, 31, 0), (42, 11, 32, 0), (43, 11, 33, 15)]
        plan = self.inputs["extraction"]
        for phase in ("onOpen", "recalculated"):
            model = plan[phase]["model"]
            model["dependencies"][0]["fromUniqueId"] = 999
            model["resources"] = [{"uniqueId": uid, "name": name, "baseCalendar": "Standard"}
                                  for uid, name in source_names.items()]
            model["assignments"] = [{"uniqueId": uid, "taskUniqueId": task, "resourceUniqueId": resource,
                                     "units": 0.5, "workMinutes": 60, "actualWorkMinutes": actual}
                                    for uid, task, resource, actual in assigned]
            model["tasks"][2]["progress"].update(workMinutes=120, actualWorkMinutes=15)

        blocked = self.api.preview_import(**self.inputs)
        self.assertFalse(blocked["canCommit"], blocked)
        dependency = next(issue for issue in blocked["issues"] if issue["code"] == "broken_dependency")
        self.assertEqual(dependency["source"]["fromUniqueId"], 999)
        self.assertEqual(blocked["counts"]["resources"], 3)
        self.assertEqual(blocked["counts"]["assignments"], 3)
        self.assertEqual(blocked["resources"], [{"sourceResourceId": uid, "sourceName": name, "selection": None}
                                                for uid, name in source_names.items()])
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"][0]["fromUniqueId"] = 10
        by_label = self.api.preview_import(**self.inputs, worker_bindings={"31": {"kind": "worker", "workerId": first.wfullname}})
        self.assertFalse(by_label["canCommit"], by_label)
        self.assertIn("worker_unavailable", {issue["code"] for issue in by_label["issues"]})

        bindings = {"31": {"kind": "worker", "workerId": first.name},
                    "32": {"kind": "worker", "workerId": second.name}, "33": {"kind": "external"}}
        preview = self.api.preview_import(**self.inputs, worker_bindings=bindings)
        self.assertTrue(preview["canCommit"], preview)
        self.assertEqual({str(row["sourceResourceId"]): row["selection"] for row in preview["resources"]}, bindings)
        request = {**self.inputs, "preview_token": preview["previewToken"], "request_id": str(uuid4())}
        swapped = {**bindings, "31": bindings["32"], "32": bindings["31"]}
        self.assertEqual(self.api.commit_import(**request, worker_bindings=swapped), {"code": "preview_changed"})
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)

        counted = ("User", "Worker", "User Timesheet")
        before = {doctype: frappe.db.count(doctype) for doctype in counted}
        result = self.api.commit_import(**request, worker_bindings=bindings)
        self.assertEqual(result.get("projectionMode"), "schedule_reference", result)
        self.assertEqual({doctype: frappe.db.count(doctype) for doctype in counted}, before)
        for doctype in ("Timesheet Detail", "User Timesheet Position", "GL Entry"):
            self.assertEqual(frappe.db.count(doctype, {"project": self.project.name}), 0, doctype)
        task = frappe.get_doc("Task", result["taskIds"]["11"])
        self.assertFalse(task.actual_time)
        saved = json.loads(frappe.db.get_value("MS Project Schedule Revision", result["scheduleRevisionId"], "schedule_json"))
        self.assertEqual(saved["workerBindings"], bindings)
        self.assertEqual(saved["taskIds"]["11"], task.name)
        self.assertEqual(saved["recalculated"]["model"]["assignments"][2]["actualWorkMinutes"], 15)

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
