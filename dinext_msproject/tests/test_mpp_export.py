import hashlib
import json
import unittest
from uuid import uuid4

from dinext_msproject.exchange import ExchangeError
from dinext_msproject.tests.test_mpp_import import extraction
from dinext_msproject.tests.test_mpp_schedule import scheduled_plan
from dinext_msproject.tests.test_profiles import draft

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
