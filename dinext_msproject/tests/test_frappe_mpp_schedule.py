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

    def _delete_managed_leaf(self, task_id):
        from dinext_msproject.api import managed, managed_structure
        from dinext_msproject.tests.test_managed_plan import TestManagedPlan, deletion_command

        project_id = self.project.name
        plan_id = managed.bind(project_id)["planId"]
        profile_id, _ = TestManagedPlan().publish_title_profile(allow_deletion=True)
        plan = managed.plan_snapshot(project_id, plan_id, profile_id)
        task = next(task for task in plan["snapshot"]["tasks"] if task["taskId"] == task_id)
        profile = plan["effectiveProfile"]
        intent = {
            "batchId": str(uuid4()), "planId": plan_id, "profileId": profile_id,
            "profileVersion": profile["profileVersion"], "profileHash": profile["profileHash"],
            "baseRevision": plan["snapshot"]["revision"], "taskId": task_id, "expectedVersion": task["version"],
        }
        preview = managed_structure.preview_task_deletion(project_id, intent)
        self.assertIn("previewToken", preview, preview)
        command = json.dumps(deletion_command(intent, preview))
        receipt = managed_structure.apply_task_deletion(project_id, command)
        self.assertIn("deletion", receipt, receipt)
        self.assertEqual(managed_structure.apply_task_deletion(project_id, command), receipt)
        self.assertFalse(frappe.db.exists("Task", task_id))
        return receipt

    def _insert_independent_schedule_row(self, *, extends_finish=False):
        from copy import deepcopy

        for stage in ("onOpen", "recalculated"):
            snapshot = self.inputs["extraction"][stage]
            rows = snapshot["model"]["tasks"]
            rows[0]["wbs"], rows[1]["wbs"], rows[2]["wbs"] = "2", "2.1", "Special-2"
            target = deepcopy(rows[1])
            target.update(uniqueId=12, name="Independent task to remove", outlineLevel=1, wbs="1")
            target["progress"]["actualDates"] = {"start": None, "finish": None}
            target["schedule"].update(start=snapshot["projectStart"], finish="2027-03-09T11:00:00", durationMinutes=120)
            if extends_finish:
                target["schedule"]["finish"] = snapshot["projectFinish"] = "2027-03-12T16:00:00"
            rows.insert(0, target)
            for position in snapshot["positions"]:
                position["rowId"] += 1
            snapshot["positions"].insert(0, {"taskUniqueId": 12, "rowId": 1, "parentUniqueId": None})

    def test_managed_deletion_keeps_the_remaining_minute_plan_and_renumbers_standard_wbs(self):
        from copy import deepcopy

        from dinext_msproject.frappe_schedule import SCHEDULE_REVISION, current_schedule_revision_id

        self._insert_independent_schedule_row()
        initial = self.confirm()
        project_id = self.project.name
        prior_id = initial["scheduleRevisionId"]
        before = self.api.revision_schedule(project_id, prior_id)
        deleted = self._delete_managed_leaf(initial["taskIds"]["12"])

        current_id = current_schedule_revision_id(project_id, deleted["revision"])
        self.assertIsNotNone(current_id, deleted)
        self.assertEqual(frappe.db.count(SCHEDULE_REVISION, {"project": project_id}), 2)
        current = self.api.revision_schedule(project_id, current_id)
        self.assertEqual(current["derivedFromScheduleRevisionId"], prior_id)
        self.assertEqual(current["importScheduleRevisionId"], prior_id)
        self.assertEqual(current["sourceSha256"], before["sourceSha256"])
        self.assertEqual(current["taskIds"], {uid: task_id for uid, task_id in before["taskIds"].items() if uid != "12"})
        for phase in ("stored", "recalculated"):
            expected = deepcopy(before[phase])
            expected["positions"].pop(0)
            expected["model"]["tasks"].pop(0)
            for position in expected["positions"]:
                position["rowId"] -= 1
            expected["model"]["tasks"][0]["wbs"] = "1"
            expected["model"]["tasks"][1]["wbs"] = "1.1"
            self.assertEqual(current[phase], expected)

    def test_managed_deletion_cannot_derive_an_unknown_project_finish(self):
        from dinext_msproject.api import mpp_export
        from dinext_msproject.frappe_schedule import SCHEDULE_REVISION, current_schedule_revision_id
        from dinext_msproject.tests.test_mpp_export import TestFrappeContractorScheduleExport

        self._insert_independent_schedule_row(extends_finish=True)
        initial = self.confirm()
        receipt = self._delete_managed_leaf(initial["taskIds"]["12"])
        self.assertIsNone(current_schedule_revision_id(self.project.name, receipt["revision"]))
        self.assertEqual(frappe.db.count(SCHEDULE_REVISION, {"project": self.project.name}), 1)
        profile = TestFrappeContractorScheduleExport().publish_profile("internal-export")
        request = mpp_export.start_schedule_export(
            self.project.name, str(uuid4()), initial["scheduleRevisionId"], receipt["revision"], profile,
        )
        self.assertEqual(request, {"code": "schedule_projection_changed"})

    def test_managed_deletion_leaves_the_schedule_unavailable_when_actual_dates_were_not_captured(self):
        from dinext_msproject.frappe_schedule import current_schedule_revision_id

        self._insert_independent_schedule_row()
        for stage in ("onOpen", "recalculated"):
            self.inputs["extraction"][stage]["model"]["tasks"][0]["progress"].pop("actualDates")
        initial = self.confirm()
        receipt = self._delete_managed_leaf(initial["taskIds"]["12"])
        self.assertIsNone(current_schedule_revision_id(self.project.name, receipt["revision"]))

    def test_managed_deletion_does_not_publish_a_renumbered_wbs_collision(self):
        from dinext_msproject.frappe_schedule import current_schedule_revision_id

        self._insert_independent_schedule_row()
        for stage in ("onOpen", "recalculated"):
            tasks = self.inputs["extraction"][stage]["model"]["tasks"]
            tasks[0]["wbs"] = "Initial"
            tasks[3]["wbs"] = "1"
        initial = self.confirm()
        receipt = self._delete_managed_leaf(initial["taskIds"]["12"])
        self.assertIsNone(current_schedule_revision_id(self.project.name, receipt["revision"]))

    def test_managed_deletion_removes_only_the_calendar_that_loses_its_last_task(self):
        from dinext_msproject.frappe_schedule import current_schedule_revision_id

        self._insert_independent_schedule_row()
        for stage in ("onOpen", "recalculated"):
            model = self.inputs["extraction"][stage]["model"]
            model["tasks"][0]["calendar"] = "Isolated task calendar"
            for group in ("weekdays", "exceptions"):
                model[group] += [{**row, "calendar": "Isolated task calendar"} for row in model[group]]
        initial = self.confirm()
        receipt = self._delete_managed_leaf(initial["taskIds"]["12"])
        current = self.api.revision_schedule(self.project.name, current_schedule_revision_id(self.project.name, receipt["revision"]))
        for stage in ("stored", "recalculated"):
            model = current[stage]["model"]
            for group in ("weekdays", "exceptions"):
                self.assertEqual({row["calendar"] for row in model[group]}, {"Standard"})

    def test_managed_deletion_after_creation_writes_a_new_revision_for_the_same_survivors(self):
        from dinext_msproject.frappe_schedule import current_schedule_revision_id

        initial = self.confirm()
        project_id = self.project.name
        before = self.api.revision_schedule(project_id, initial["scheduleRevisionId"])
        created = self._create_managed_leaf()
        created_revision_id = current_schedule_revision_id(project_id, created["revision"])
        deleted = self._delete_managed_leaf(created["createdTask"]["taskId"])
        current_id = current_schedule_revision_id(project_id, deleted["revision"])
        self.assertIsNotNone(current_id)
        self.assertNotIn(current_id, (created_revision_id, initial["scheduleRevisionId"]))
        current = self.api.revision_schedule(project_id, current_id)
        self.assertEqual(current["derivedFromScheduleRevisionId"], created_revision_id)
        self.assertEqual(current["importScheduleRevisionId"], initial["scheduleRevisionId"])
        for phase in ("stored", "recalculated", "taskIds"):
            self.assertEqual(current[phase], before[phase])

    def test_managed_fields_create_one_revision_and_keep_the_existing_minute_model(self):
        from copy import deepcopy

        from dinext_msproject.api import managed, profiles
        from dinext_msproject.frappe_schedule import SCHEDULE_REVISION, current_schedule_revision_id
        from dinext_msproject.tests.test_managed_plan import managed_batch
        from dinext_msproject.tests.test_profiles import draft, mapping

        initial = self.confirm()
        project_id, old_id = self.project.name, initial["scheduleRevisionId"]
        before = self.api.revision_schedule(project_id, old_id)
        plan_id = managed.bind(project_id)["planId"]
        profile_id = uuid4().hex
        type_id = frappe.get_doc({"doctype": "Task Type", "name": f"MSP-{profile_id}"}).insert().name
        type_mapping = mapping("task.workType", "type", "pjTaskText12")
        type_mapping["transform"] = {"id": "lookupByCode", "version": 1, "catalog": "catalog.workType"}
        profiles.save_draft(profile_id, {
            "label": "Synthetic minute revision edits", "projectType": None, "isDefault": False,
            "profile": draft(mapping("task.title", "subject"), type_mapping),
            "catalogBindings": {"catalog.workType": {"doctype": "Task Type", "codeField": "name"}},
        })
        preview = profiles.preview(profile_id)
        published = profiles.publish(profile_id, str(uuid4()), preview["previewToken"], preview["activeRevision"])
        self.assertIn("profileVersion", published, published)

        names = {"10": "Updated first scheduled task", "11": "Updated second scheduled task"}
        updates = {
            before["taskIds"]["10"]: {"title": names["10"], "typeId": type_id},
            before["taskIds"]["11"]: {"title": names["11"]},
        }
        plan = managed.plan_snapshot(project_id, plan_id, profile_id)
        batch = managed_batch(plan, updates)
        receipt = managed.apply_batch(project_id, batch)
        self.assertEqual(receipt.get("applied"), 2, receipt)
        self.assertEqual(managed.apply_batch(project_id, batch), receipt)
        revision_id = current_schedule_revision_id(project_id, receipt["revision"])
        self.assertIsNotNone(revision_id, receipt)
        current = self.api.revision_schedule(project_id, revision_id, lock=True)
        self.assertNotEqual(revision_id, old_id)
        self.assertEqual(current["derivedFromScheduleRevisionId"], old_id)
        self.assertEqual(current["importScheduleRevisionId"], old_id)
        self.assertEqual(current["sourceSha256"], before["sourceSha256"])
        self.assertEqual(current["taskIds"], before["taskIds"])
        for phase in ("stored", "recalculated"):
            expected = deepcopy(before[phase])
            for row in expected["model"]["tasks"]:
                uid = str(row["uniqueId"])
                if uid in names:
                    row["name"] = names[uid]
            self.assertEqual(current[phase], expected)
        self.assertEqual(current["nativeProjection"]["tasks"]["10"]["planning"]["type"], type_id)
        self.assertEqual(self.api.revision_schedule(project_id, old_id, frozen_export=True), before)

        latest = managed.plan_snapshot(project_id, plan_id, profile_id)
        repeated_values = managed.apply_batch(project_id, managed_batch(latest, updates))
        self.assertEqual(repeated_values["revision"], receipt["revision"])
        self.assertEqual(frappe.db.count(SCHEDULE_REVISION, {"project": project_id}), 2)

        reset = managed.apply_batch(project_id, managed_batch(latest, {before["taskIds"]["10"]: {"typeId": None}}))
        self.assertEqual(reset.get("applied"), 1, reset)
        cleared_id = current_schedule_revision_id(project_id, reset["revision"])
        self.assertIsNotNone(cleared_id, reset)
        cleared = self.api.revision_schedule(project_id, cleared_id)
        self.assertEqual(cleared["derivedFromScheduleRevisionId"], revision_id)
        self.assertEqual(cleared["importScheduleRevisionId"], old_id)
        self.assertFalse(cleared["nativeProjection"]["tasks"]["10"]["planning"]["type"])
        self.assertEqual(cleared["recalculated"], current["recalculated"])

    def test_managed_rename_does_not_renew_a_schedule_after_an_unexpected_date_change(self):
        from dinext_msproject.api import managed
        from dinext_msproject.frappe_schedule import SCHEDULE_REVISION, current_schedule_revision_id
        from dinext_msproject.frappe_store import FrappeExchangeStore

        initial = self.confirm()
        project_id = self.project.name
        renamed = initial["taskIds"]["10"]
        changed_date = initial["taskIds"]["11"]
        save_task = FrappeExchangeStore.save_task

        def save_with_schedule_change(store, task, changes):
            save_task(store, task, changes)
            frappe.db.set_value("Task", changed_date, "exp_start_date", "2027-03-11")

        batch = self._managed_rename(renamed)
        with patch.object(FrappeExchangeStore, "save_task", save_with_schedule_change):
            receipt = managed.apply_batch(project_id, batch)
        self.assertEqual(receipt.get("applied"), 1, receipt)
        self.assertEqual(frappe.db.get_value("Task", renamed, "subject"), "Confirmed journal rename")
        self.assertIsNone(current_schedule_revision_id(project_id, receipt["revision"]))
        self.assertEqual(frappe.db.count(SCHEDULE_REVISION, {"project": project_id}), 1)
        with self.assertRaisesRegex(ExchangeError, "schedule_projection_changed"):
            self.api.revision_schedule(project_id, initial["scheduleRevisionId"])

    def test_managed_rename_does_not_renew_a_schedule_after_a_project_date_change(self):
        from dinext_msproject.api import managed
        from dinext_msproject.frappe_schedule import current_schedule_revision_id
        from dinext_msproject.frappe_store import FrappeExchangeStore

        initial = self.confirm()
        project_id = self.project.name
        batch = self._managed_rename(initial["taskIds"]["10"])
        save_task = FrappeExchangeStore.save_task

        def save_with_project_change(store, task, changes):
            save_task(store, task, changes)
            frappe.db.set_value("Project", project_id, "expected_end_date", "2027-04-03", update_modified=False)

        with patch.object(FrappeExchangeStore, "save_task", save_with_project_change):
            receipt = managed.apply_batch(project_id, batch)
        self.assertEqual(receipt.get("applied"), 1, receipt)
        self.assertIsNone(current_schedule_revision_id(project_id, receipt["revision"]))

    def test_managed_rename_preserves_a_concurrently_edited_project(self):
        from dinext_msproject.api import managed
        from dinext_msproject.frappe_store import FrappeExchangeStore

        initial = self.confirm()
        project_id = self.project.name
        task_id = initial["taskIds"]["10"]
        batch = self._managed_rename(task_id)
        before = frappe.db.get_value("Task", task_id, "subject")
        earlier_project = frappe.get_doc("Project", project_id)
        frappe.db.set_value("Project", project_id, "project_name", "Concurrent schedule project name", update_modified=False)
        read_project = FrappeExchangeStore.read_project

        def read_project_with_prior_snapshot(store, name, *, for_update=False):
            return read_project(store, name, for_update=True) if for_update else earlier_project

        with patch.object(FrappeExchangeStore, "read_project", read_project_with_prior_snapshot):
            result = managed.apply_batch(project_id, batch)
        self.assertEqual(result, {"code": "stale_project"})
        self.assertEqual(frappe.db.get_value("Project", project_id, "project_name"), "Concurrent schedule project name")
        self.assertEqual(frappe.db.get_value("Task", task_id, "subject"), before)

    def test_managed_rename_still_applies_when_the_source_contains_text(self):
        from dinext_msproject.api import managed
        from dinext_msproject.frappe_schedule import SCHEDULE_REVISION, current_schedule_revision_id

        initial = self.confirm()
        project_id = self.project.name
        task_id = initial["taskIds"]["10"]
        batch = self._managed_rename(task_id)
        source_id = frappe.db.get_value(SCHEDULE_REVISION, initial["scheduleRevisionId"], "source_file")
        file_class = type(frappe.get_doc("File", source_id))
        get_content = file_class.get_content

        def get_replaced_content(source):
            return "damaged source" if source.name == source_id else get_content(source)

        with patch.object(file_class, "get_content", get_replaced_content):
            receipt = managed.apply_batch(project_id, batch)
        self.assertEqual(receipt.get("applied"), 1, receipt)
        self.assertEqual(frappe.db.get_value("Task", task_id, "subject"), "Confirmed journal rename")
        self.assertIsNone(current_schedule_revision_id(project_id, receipt["revision"]))

    def _managed_rename(self, task_id):
        from dinext_msproject.api import managed
        from dinext_msproject.tests.test_managed_plan import TestManagedPlan, managed_batch

        project_id = self.project.name
        plan_id = managed.bind(project_id)["planId"]
        profile_id, _ = TestManagedPlan().publish_title_profile()
        snapshot = managed.plan_snapshot(project_id, plan_id, profile_id)
        return managed_batch(snapshot, {task_id: {"title": "Confirmed journal rename"}})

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

    def test_protected_export_selects_a_saved_revision_after_the_current_schedule_changes(self):
        from dinext_msproject.api import mpp_export
        from dinext_msproject.tests.test_mpp_export import TestFrappeContractorScheduleExport, signed_output

        for phase in ("onOpen", "recalculated"):
            summary = self.inputs["extraction"][phase]["model"]["tasks"][0]
            summary["effortDriven"] = summary["constraint"]["type"] = None
        initial = self.confirm()
        created = self._create_managed_leaf()
        project_id = self.project.name
        export = TestFrappeContractorScheduleExport()
        profile_id = export.publish_profile("internal-export")
        verifier, key, config = export.verifier(purpose="internal")
        start = mpp_export.start_internal_schedule_export

        with patch.dict(frappe.conf, config):
            context = export.export_context(project_id)
            current = context["revision"]
            self.assertEqual(current["sourceRevision"], created["revision"])
            historical, = context["savedRevisions"]
            self.assertEqual(historical["id"], initial["scheduleRevisionId"])
            self.assertEqual(historical["sourceRevision"], initial["sourceRevision"])
            self.assertEqual(historical["purposes"], ["internal-export"])
            request = {"project_id": project_id, "profile_id": profile_id, "request_id": str(uuid4()),
                       "schedule_revision_id": historical["id"], "source_revision": historical["sourceRevision"]}

            self.assertEqual(start(**request), {"code": "stale_revision"})
            self.assertEqual(start(**{**request, "source_revision": current["sourceRevision"]},
                                   use_saved_revision=True), {"code": "stale_revision"})
            saved_job = start(**request, use_saved_revision=True)
            self.assertIn("exportId", saved_job, saved_job)
            current_job = start(project_id, str(uuid4()), current["id"], current["sourceRevision"], profile_id)
            self.assertIn("exportId", current_job, current_job)

            task_id = initial["taskIds"]["11"]
            frappe.db.set_value("Task", task_id, "subject", "Edited after both MPP requests")
            self.assertEqual(start(**request, use_saved_revision=True), saved_job)
            self.assertEqual(start(**request), {"code": "request_id_reused"})

            try:
                frappe.set_user(verifier)
                for job, count in ((saved_job, 3), (current_job, 4)):
                    worker = mpp_export.load_internal_export_manifest(job["exportId"])
                    self.assertEqual(worker.get("manifestSha256"), job["manifestSha256"], worker)
                    manifest = worker["manifest"]
                    self.assertEqual(len(json.loads(manifest)["snapshot"]["model"]["tasks"]), count)
                    self.assertNotIn("Edited after both MPP requests", manifest)
                    self.assertEqual(mpp_export.finish_internal_export(
                        job["exportId"], **signed_output(manifest, key, internal=True))["state"], "ready")
            finally:
                frappe.set_user("Administrator")
            for job, revision_id in ((saved_job, historical["id"]), (current_job, current["id"])):
                report = mpp_export.download_internal_export(job["exportId"], "report").json
                self.assertEqual(report["scheduleRevisionId"], revision_id)
                self.assertEqual(report["manifestSha256"], job["manifestSha256"])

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
