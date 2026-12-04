import base64
import hashlib
import json
import unittest
from copy import deepcopy
from uuid import uuid4

from dinext_msproject.exchange import ExchangeError
from dinext_msproject.tests.test_mpp_import import SOURCE, extraction
from dinext_msproject.tests.test_mpp_schedule import scheduled_plan
from dinext_msproject.tests.test_profiles import draft, mapping

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


class TestDraftManifest(unittest.TestCase):
    def test_manifest_contains_only_opaque_task_ids_and_unicode_titles(self):
        from dinext_msproject.mpp_export import draft_manifest

        edition = str(uuid4())
        manifest = json.loads(draft_manifest(edition, [("TASK-SITE-01", "Монтаж"), ("TASK-SITE-02", "Проверка")]))
        self.assertEqual(set(manifest), {"schemaVersion", "kind", "revisionId", "tasks"})
        self.assertEqual(manifest["revisionId"], edition)
        self.assertEqual(manifest["kind"], "draft")
        self.assertEqual([row["name"] for row in manifest["tasks"]], ["Монтаж", "Проверка"])
        self.assertNotIn("TASK-SITE-01", json.dumps(manifest))
        self.assertNotEqual(manifest["tasks"][0]["taskId"], manifest["tasks"][1]["taskId"])

    def test_manifest_rejects_non_exportable_titles_and_duplicate_identity(self):
        from dinext_msproject.mpp_export import draft_manifest

        for rows in ([], [("T-1", "line\nbreak")], [("T-1", "First"), ("T-1", "Second")]):
            with self.subTest(rows=rows), self.assertRaisesRegex(ExchangeError, "unsupported_draft_tasks"):
                draft_manifest(str(uuid4()), rows)


class TestScheduleManifest(unittest.TestCase):
    @staticmethod
    def snapshot():
        snapshot = scheduled_plan()["recalculated"]
        section = snapshot["model"]["tasks"][0]
        section["effortDriven"] = None
        section["constraint"]["type"] = None
        return snapshot

    def test_frozen_schedule_uses_the_recalculated_native_snapshot(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        expected = self.snapshot()
        manifest = schedule_manifest(revision_id, expected)
        self.assertEqual(json.loads(manifest), {
            "schemaVersion": 1, "kind": "schedule", "revisionId": revision_id, "snapshot": expected,
        })
        self.assertIn("Монтаж", manifest)

    def test_schedule_manifest_blocks_mixed_or_nonfinite_input(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        snapshot = self.snapshot()
        snapshot["projectId"] = "PRIVATE-TASK-01"
        with self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
            schedule_manifest(revision_id, snapshot)
        del snapshot["projectId"]
        snapshot["model"]["dependencies"].append({
            "fromUniqueId": 9, "toUniqueId": 11, "type": 1, "lagMinutes": float("nan"), "lagUnit": 3,
        })
        with self.assertRaises(ExchangeError):
            schedule_manifest(revision_id, snapshot)

    def test_rejects_unscheduled_and_non_native_summary_fields_before_freezing(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        snapshot = self.snapshot()
        snapshot["model"]["tasks"][0]["effortDriven"] = False
        for invalid in (snapshot, extraction()["recalculated"]):
            with self.subTest(invalid=invalid["title"]), self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                schedule_manifest(revision_id, invalid)

    def test_rejects_duplicate_link_endpoints_and_unverified_midnight_shifts(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        duplicate = self.snapshot()
        edges = duplicate["model"]["dependencies"]
        edges.append({**edges[0], "type": 3})
        midnight = self.snapshot()
        midnight["model"]["exceptions"][0]["shifts"][0]["finishMinute"] = 1440
        for invalid in (duplicate, midnight):
            with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                schedule_manifest(revision_id, invalid)


class TestContractorScheduleManifest(unittest.TestCase):
    def test_rejects_dates_and_lags_outside_native_writer_limits(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        for change in ("project-start", "status-date", "task-deadline", "lag-overflow"):
            with self.subTest(change=change):
                snapshot = TestScheduleManifest.snapshot()
                if change == "project-start":
                    snapshot["projectStart"] = "2027-03-05T09:00:01"
                elif change == "status-date":
                    snapshot["model"]["statusDate"] = "2027-03-05T09:00:00.0000001"
                elif change == "task-deadline":
                    snapshot["model"]["tasks"][1]["constraint"]["deadline"] = "2027-03-05T09:00:01"
                else:
                    snapshot["model"]["dependencies"][0].update(lagMinutes=-(2**31), lagUnit=3)
                with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                    contractor_schedule_manifest(str(uuid4()), snapshot)

    def test_aliases_text_and_native_ids_without_losing_schedule_or_references(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        source = TestScheduleManifest.snapshot()
        source.update(title="PRIVATE Project Title", projectCalendar="PRIVATE Primary Calendar")
        model = source["model"]
        for task in model["tasks"]:
            task.update(name="PRIVATE Task Name", wbs="PRIVATE WBS")
        model["tasks"][1]["calendar"] = "PRIVATE Resource Calendar"
        model["weekdays"] = [
            {**weekday, "calendar": calendar}
            for weekday in model["weekdays"]
            for calendar in (source["projectCalendar"], "PRIVATE Resource Calendar")
        ]
        for exception in model["exceptions"]:
            exception.update(calendar=source["projectCalendar"], name="PRIVATE Exception Name")
        model["resources"] = [{"uniqueId": 70, "name": "PRIVATE Worker", "baseCalendar": "PRIVATE Resource Calendar"}]
        model["assignments"] = [{"uniqueId": 80, "taskUniqueId": 10, "resourceUniqueId": 70,
                                 "units": 0.5, "workMinutes": 240, "actualWorkMinutes": 60}]
        source["positions"][2]["rowId"] = 30
        model["tasks"].reverse()
        unchanged = deepcopy(source)

        revision_id = str(uuid4())
        result = contractor_schedule_manifest(revision_id, source)
        self.assertEqual(source, unchanged)
        self.assertNotIn("PRIVATE", result)
        manifest = json.loads(result)
        self.assertEqual(set(manifest), {"schemaVersion", "kind", "revisionId", "snapshot"})
        self.assertEqual(manifest["kind"], "contractor-schedule")
        self.assertEqual(manifest["revisionId"], revision_id)
        snapshot = manifest["snapshot"]
        self.assertEqual(snapshot["title"], "Contractor schedule (draft)")
        self.assertEqual(snapshot["projectCalendar"], "Calendar 1")
        self.assertEqual(snapshot["positions"], [
            {"taskUniqueId": uid, "rowId": uid, "parentUniqueId": parent} for uid, parent in ((1, None), (2, 1), (3, 1))
        ])
        self.assertEqual(snapshot["projectStart"], source["projectStart"])
        self.assertEqual(snapshot["projectFinish"], source["projectFinish"])
        external = snapshot["model"]
        self.assertEqual([(row["uniqueId"], row["name"], row["wbs"]) for row in external["tasks"]],
                         [(1, "Task 1", "1"), (2, "Task 2", "1.1"), (3, "Task 3", "1.2")])
        self.assertEqual(external["tasks"][1]["calendar"], "Calendar 2")
        for task, original in zip(external["tasks"], reversed(model["tasks"])):
            for key in ("schedule", "constraint", "progress", "baseline", "manual", "summary", "milestone"):
                self.assertEqual(task[key], original[key])
        self.assertEqual(external["dependencies"], [{**model["dependencies"][0], "fromUniqueId": 2, "toUniqueId": 3}])
        self.assertEqual(external["resources"], [{"uniqueId": 1, "name": "Resource 1", "baseCalendar": "Calendar 2"}])
        self.assertEqual(external["assignments"], [{**model["assignments"][0], "uniqueId": 1,
                                                  "taskUniqueId": 2, "resourceUniqueId": 1}])
        self.assertEqual(external["weekdays"], [
            {**weekday, "calendar": f"Calendar {index}"}
            for index in (1, 2) for weekday in model["weekdays"] if weekday["calendar"] == source["projectCalendar"]
        ])
        self.assertEqual(external["exceptions"], [{**model["exceptions"][0], "calendar": "Calendar 1", "name": "Exception 1"}])

    def test_rejects_metadata_or_schedule_with_missing_dependency_data(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        unauthorized = TestScheduleManifest.snapshot()
        unauthorized["model"]["tasks"][0]["schedule"]["notes"] = "PRIVATE Internal Scheduling Field"
        with self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
            contractor_schedule_manifest(str(uuid4()), unauthorized)

        broken = TestScheduleManifest.snapshot()
        broken["model"]["dependencies"][0]["toUniqueId"] = 99
        with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
            contractor_schedule_manifest(str(uuid4()), broken)


@unittest.skipUnless(frappe is not None, "requires a Frappe test site")
class TestFrappeDraftExport(FrappeTestCase):
    def test_freezes_draft_only_when_the_native_task_has_no_schedule(self):
        from dinext_msproject.api import profiles
        from dinext_msproject.api.mpp_export import start_draft_export
        from dinext_msproject.api.v1 import snapshot
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        project = make_project()
        task = frappe.get_doc({"doctype": "Task", "project": project.name, "subject": "Подготовка"}).insert()
        profile_id = uuid4().hex
        profiles.save_draft(profile_id, {
            "label": "Draft export test", "projectType": None, "isDefault": False,
            "profile": draft(template="internal-export"),
        })
        review = profiles.preview(profile_id)
        self.assertEqual(review["issues"], [])
        result = profiles.publish(profile_id, str(uuid4()), review["previewToken"], review["activeRevision"])
        self.assertIn("profileVersion", result, result)

        request_id = str(uuid4())
        revision = snapshot(project.name)["revision"]
        self.assertEqual(start_draft_export(project.name, request_id, revision, False, profile_id),
                         {"code": "draft_confirmation_required"})
        frozen = start_draft_export(project.name, request_id, revision, True, profile_id)
        if task.exp_start_date or task.exp_end_date:
            self.assertEqual(frozen, {"code": "unsupported_draft_tasks"})
            self.assertFalse(frappe.db.exists("MS Project Export Snapshot", {"project": project.name}))
            return
        self.assertIn("manifest", frozen, frozen)
        self.assertEqual(frozen, start_draft_export(project.name, request_id, revision, True, profile_id))
        self.assertEqual(frozen["manifestSha256"], hashlib.sha256(frozen["manifest"].encode("utf-8")).hexdigest())
        self.assertEqual(json.loads(frozen["manifest"])["tasks"][0]["name"], task.subject)
        self.assertNotIn(task.name, frozen["manifest"])
        task.subject = "New name"
        task.save()
        self.assertEqual(start_draft_export(project.name, request_id, revision, True, profile_id),
                         {"code": "stale_revision"})


@unittest.skipUnless(frappe is not None, "requires a Frappe test site")
class TestFrappeContractorScheduleExport(FrappeTestCase):
    def publish_profile(self, purpose, *mappings):
        from dinext_msproject.api import profiles

        profile_id = uuid4().hex
        profiles.save_draft(profile_id, {
            "label": "Synthetic schedule export", "projectType": None, "isDefault": False,
            "profile": draft(*mappings, template=purpose),
        })
        check = profiles.preview(profile_id)
        version = profiles.publish(profile_id, str(uuid4()), check["previewToken"], check["activeRevision"])
        self.assertIn("profileVersion", version, version)
        return profile_id

    def test_current_role_and_published_profile_guard_frozen_retry(self):
        from dinext_msproject.api import mpp
        from dinext_msproject.api.mpp_export import start_contractor_schedule_export, start_schedule_export
        from dinext_msproject.tests.fixtures import make_project
        from dinext_msproject.tests.test_frappe_mpp_import import _existing_project_fixture

        role = "MS Project Contractor Exporter"
        frappe.set_user("Administrator")
        admin = frappe.get_doc("User", "Administrator")
        admin.remove_roles(role)
        project = _existing_project_fixture(make_project)
        initial = self.publish_profile("initial-import")
        external = self.publish_profile("contractor-export")
        internal = self.publish_profile("internal-export")
        mapped = self.publish_profile("contractor-export", mapping(field="subject", direction="export"))
        plan = scheduled_plan()
        for state in (plan["onOpen"], plan["recalculated"]):
            section = state["model"]["tasks"][0]
            section["constraint"]["type"] = section["effortDriven"] = None
        import_args = {"project_id": project.name, "source_name": "synthetic-contractor.mpp",
                       "source_base64": base64.b64encode(SOURCE).decode(), "extraction": plan,
                       "profile_id": initial, "compatibility_confirmed": True, "schedule_projection": True}
        checked = mpp.preview_import(**import_args)
        self.assertTrue(checked.get("canCommit"), checked)
        revision = mpp.commit_import(**import_args, preview_token=checked["previewToken"], request_id=str(uuid4()))

        args = {"project_id": project.name, "request_id": str(uuid4()), "source_revision": revision["sourceRevision"],
                "schedule_revision_id": revision["scheduleRevisionId"], "profile_id": external}
        forbidden = {"code": "forbidden"}
        self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), forbidden)
        admin.add_roles(role)
        self.assertEqual(start_contractor_schedule_export(**args), {"code": "draft_confirmation_required"})
        self.assertEqual(start_contractor_schedule_export(**{**args, "profile_id": internal}, confirmed_draft=True),
                         {"code": "profile_not_available"})
        self.assertEqual(start_contractor_schedule_export(**{**args, "profile_id": mapped}, confirmed_draft=True),
                         {"code": "unsupported_schedule_profile"})
        self.assertEqual(start_contractor_schedule_export(**{**args, "schedule_revision_id": str(uuid4())}, confirmed_draft=True),
                         {"code": "schedule_revision_not_found"})
        self.assertFalse(frappe.db.exists("MS Project Export Snapshot", {"project": project.name}))

        frozen = start_contractor_schedule_export(**args, confirmed_draft=True)
        self.assertIn("manifest", frozen, frozen)
        self.assertEqual(frozen["manifestSha256"], hashlib.sha256(frozen["manifest"].encode()).hexdigest())
        self.assertEqual(frozen["policy"]["profileId"], external)
        self.assertEqual(json.loads(frozen["manifest"])["kind"], "contractor-schedule")
        self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), frozen)
        self.assertEqual(start_schedule_export(**{**args, "profile_id": internal}), {"code": "request_id_reused"})
        self.assertEqual(frappe.db.count("MS Project Export Snapshot", {"project": project.name}), 1)
        admin.remove_roles(role)
        self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), forbidden)
