"""Exercise Project task moves against the native Task tree and minute revision."""

import base64
import json
import unittest
from copy import deepcopy
from uuid import uuid4

from dinext_msproject.tests.test_frappe_mpp_import import _existing_project_fixture
from dinext_msproject.tests.test_mpp_import import SOURCE
from dinext_msproject.tests.test_mpp_schedule import scheduled_plan
from dinext_msproject.tests.test_profiles import draft, mapping

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


@unittest.skipUnless(frappe is not None, "requires a Frappe test site")
class TestManagedMove(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.api import managed, mpp
        from dinext_msproject.frappe_schedule import revision_schedule
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        self.project = _existing_project_fixture(make_project).name
        self.plan_id = managed.bind(self.project)["planId"]
        profile = self._publish_profile({"schemaVersion": 1, "template": {"id": "initial-import", "version": 1},
                                         "mappings": []})
        extraction = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            snapshot = extraction[phase]
            model = snapshot["model"]
            for row, wbs in zip(model["tasks"], ("1", "1.1", "1.2"), strict=True):
                row["wbs"] = wbs
            target_group = deepcopy(model["tasks"][0])
            target_group.update(uniqueId=12, name="Другая группа", wbs="2")
            target_group["schedule"] = deepcopy(model["tasks"][2]["schedule"])
            neighbor = deepcopy(model["tasks"][2])
            neighbor.update(uniqueId=13, name="Работа в другой группе", wbs="2.1")
            model["tasks"].extend((target_group, neighbor))
            snapshot["positions"].extend((
                {"taskUniqueId": 12, "rowId": 4, "parentUniqueId": None},
                {"taskUniqueId": 13, "rowId": 5, "parentUniqueId": 12},
            ))
            for uid in (9, 10):
                worked = next(task for task in model["tasks"] if task["uniqueId"] == uid)
                worked["progress"].update(workMinutes=480, actualWorkMinutes=120,
                    percentComplete=25, percentWorkComplete=25,
                    actualDates={"start": model["tasks"][1]["schedule"]["start"], "finish": None})
        inputs = {"project_id": self.project, "source_name": "qa-task-move.mpp",
                  "source_base64": base64.b64encode(SOURCE).decode(), "extraction": extraction,
                  "profile_id": profile, "compatibility_confirmed": True, "schedule_projection": True}
        preview = mpp.preview_import(**inputs)
        self.assertTrue(preview.get("canCommit"), preview)
        imported = mpp.commit_import(**inputs, preview_token=preview["previewToken"], request_id=str(uuid4()))
        self.revision_id = imported["scheduleRevisionId"]
        self.original = revision_schedule(self.project, self.revision_id)
        self.task_ids = self.original["taskIds"]

    def _publish_profile(self, profile):
        from dinext_msproject.api import profiles

        profile_id = uuid4().hex
        saved = profiles.save_draft(profile_id, {"label": "Synthetic task move test", "projectType": None,
                                                "isDefault": False, "profile": profile})
        self.assertIn("draftRevision", saved, saved)
        checked = profiles.preview(profile_id)
        self.assertFalse(checked["issues"], checked)
        result = profiles.publish(profile_id, str(uuid4()), checked["previewToken"], checked["activeRevision"])
        self.assertIn("profileVersion", result, result)
        return profile_id

    def _intent(self, *, allowed=True):
        from dinext_msproject.api import managed

        profile = self._publish_profile({**draft(mapping("task.title", "subject")), "allowTaskMove": allowed})
        plan = managed.plan_snapshot(self.project, self.plan_id, profile)
        effective = plan["effectiveProfile"]
        return {
            "schemaVersion": 1, "batchId": str(uuid4()),
            **{field: plan[field] for field in ("planId", "siteId", "userId")},
            **{field: effective[field] for field in ("profileId", "profileVersion", "profileHash")},
            "baseRevision": plan["snapshot"]["revision"], "scheduleRevisionId": self.revision_id,
            "taskId": self.task_ids["10"], "parentTaskId": self.task_ids["12"], "beforeTaskId": self.task_ids["13"],
        }

    def _summary_changes(self):
        rows = {row["uniqueId"]: row for row in self.original["recalculated"]["model"]["tasks"]}
        return [
            {"taskId": self.task_ids["9"], **rows[11]["schedule"],
             "percentComplete": rows[11]["progress"]["percentComplete"]},
            {"taskId": self.task_ids["12"], **rows[9]["schedule"],
             "percentComplete": rows[9]["progress"]["percentComplete"]},
        ]

    def _command(self, intent, preview, changes):
        return {"intent": intent, "previewToken": preview["previewToken"], "validUntil": preview["validUntil"],
                "summaryChanges": changes}

    def test_moves_task_and_preserves_minute_model_with_idempotent_receipt(self):
        from dinext_msproject.api.managed_move import apply_task_move, preview_task_move
        from dinext_msproject.frappe_schedule import revision_schedule

        intent = self._intent()
        preview = preview_task_move(self.project, intent)
        self.assertEqual([row["taskId"] for row in preview["positions"]],
                         [self.task_ids[uid] for uid in ("9", "11", "12", "10", "13")], preview)
        self.assertEqual(frappe.db.get_value("Task", self.task_ids["10"], "parent_task"), self.task_ids["9"])
        command = self._command(intent, preview, self._summary_changes())
        frozen = json.dumps(command, separators=(",", ":"))
        result = apply_task_move(self.project, frozen)
        self.assertEqual(result.get("applied"), 1, result)
        self.assertEqual(apply_task_move(self.project, frozen), result)
        self.assertEqual(frappe.db.get_value("Task", self.task_ids["10"], "parent_task"), self.task_ids["12"])
        if frappe.get_meta("Task").has_field("custom_tree_order"):
            order = [frappe.db.get_value("Task", self.task_ids[uid], "custom_tree_order") for uid in ("10", "13")]
            self.assertLess(order[0], order[1])
        saved = revision_schedule(self.project, result["scheduleRevisionId"])
        self.assertEqual(saved["taskIds"], self.task_ids)
        self.assertEqual(saved["derivedFromScheduleRevisionId"], self.revision_id)
        for phase in ("stored", "recalculated"):
            old = self.original[phase]["model"]
            new = saved[phase]["model"]
            for field in ("assignments", "dependencies", "exceptions", "weekdays"):
                self.assertEqual(new[field], old[field])
            moved = next(row for row in new["tasks"] if row["uniqueId"] == 10)
            self.assertEqual(moved["wbs"], "2.1")
            self.assertEqual(moved["schedule"], next(row for row in old["tasks"] if row["uniqueId"] == 10)["schedule"])
            self.assertEqual([row["taskUniqueId"] for row in saved[phase]["positions"]], [9, 11, 12, 10, 13])

    def test_rejects_leaf_parent_cycle_and_disabled_profile_before_writing(self):
        from dinext_msproject.api.managed_move import preview_task_move

        self.assertEqual(preview_task_move(self.project, self._intent(allowed=False)), {"code": "task_move_disabled"})
        intent = self._intent()
        self.assertEqual(preview_task_move(self.project, {**intent, "parentTaskId": self.task_ids["11"],
                                                         "beforeTaskId": None}), {"code": "task_move_invalid_parent"})
        self.assertEqual(preview_task_move(self.project, {**intent, "taskId": self.task_ids["12"],
                                                         "beforeTaskId": None}), {"code": "task_move_cycle"})
        self.assertEqual(frappe.db.get_value("Task", self.task_ids["10"], "parent_task"), self.task_ids["9"])

    def test_refuses_reorder_after_preview_even_when_modified_did_not_change(self):
        from dinext_msproject.api.managed_move import apply_task_move, preview_task_move

        if not frappe.get_meta("Task").has_field("custom_tree_order"):
            self.skipTest("requires the native task tree order field")
        intent = self._intent()
        preview = preview_task_move(self.project, intent)
        command = self._command(intent, preview, self._summary_changes())
        frappe.db.set_value("Task", self.task_ids["13"], "custom_tree_order", 90, update_modified=False)
        self.assertEqual(apply_task_move(self.project, json.dumps(command)), {"code": "preview_changed"})
        self.assertEqual(frappe.db.get_value("Task", self.task_ids["10"], "parent_task"), self.task_ids["9"])

    def test_refuses_to_overwrite_an_order_changed_in_desk_before_preview(self):
        from dinext_msproject.api.managed_move import preview_task_move

        if not frappe.get_meta("Task").has_field("custom_tree_order"):
            self.skipTest("requires the native task tree order field")
        intent = self._intent()
        frappe.db.set_value("Task", self.task_ids["10"], "custom_tree_order", 90, update_modified=False)
        self.assertEqual(preview_task_move(self.project, intent), {"code": "stale_tree_order"})
        self.assertEqual(frappe.db.get_value("Task", self.task_ids["10"], "parent_task"), self.task_ids["9"])

    def test_snapshot_offers_a_move_revision_only_for_an_enabled_profile(self):
        from dinext_msproject.api import managed

        enabled = self._intent()["profileId"]
        disabled = self._intent(allowed=False)["profileId"]
        snapshot = managed.plan_snapshot(self.project, self.plan_id, enabled)
        self.assertEqual(snapshot.get("taskMoveScheduleRevisionId"), self.revision_id)
        self.assertNotIn("taskMoveScheduleRevisionId", managed.plan_snapshot(self.project, self.plan_id, disabled))

    def test_rejects_candidate_changing_an_unrelated_leaf(self):
        from dinext_msproject.api.managed_move import apply_task_move, preview_task_move

        intent = self._intent()
        preview = preview_task_move(self.project, intent)
        changes = self._summary_changes()
        changes[0]["taskId"] = self.task_ids["11"]
        result = apply_task_move(self.project, json.dumps(self._command(intent, preview, changes)))
        self.assertEqual(result, {"code": "move_schedule_unverified"})
        self.assertEqual(frappe.db.get_value("Task", self.task_ids["10"], "parent_task"), self.task_ids["9"])

    def test_updates_only_verified_summary_progress_from_unchanged_children(self):
        from dinext_msproject.api.managed_move import apply_task_move, preview_task_move
        from dinext_msproject.frappe_schedule import revision_schedule

        intent = self._intent()
        preview = preview_task_move(self.project, intent)
        source, target = self._summary_changes()
        source["percentComplete"] = 0
        command = self._command(intent, preview, [source, target])
        actual_start = self.original["recalculated"]["model"]["tasks"][1]["progress"]["actualDates"]["start"]
        command["summaryProgress"] = [
            {"taskId": self.task_ids["9"], "workMinutes": 0, "actualWorkMinutes": 0, "percentWorkComplete": 0,
             "actualStart": None, "actualFinish": None, "milestone": False},
            {"taskId": self.task_ids["12"], "workMinutes": 480, "actualWorkMinutes": 120, "percentWorkComplete": 25,
             "actualStart": actual_start, "actualFinish": None, "milestone": False},
        ]
        forged = deepcopy(command)
        forged["summaryProgress"][1]["actualWorkMinutes"] = 180
        self.assertEqual(apply_task_move(self.project, json.dumps(forged)), {"code": "move_schedule_unverified"})
        self.assertEqual(frappe.db.get_value("Task", self.task_ids["10"], "parent_task"), self.task_ids["9"])
        frozen = json.dumps(command)
        applied = apply_task_move(self.project, frozen)
        self.assertEqual(applied.get("applied"), 1, applied)
        self.assertEqual(apply_task_move(self.project, frozen), applied)
        saved = revision_schedule(self.project, applied["scheduleRevisionId"])
        for phase in ("stored", "recalculated"):
            previous = {row["uniqueId"]: row["progress"] for row in self.original[phase]["model"]["tasks"]}
            current = {row["uniqueId"]: row["progress"] for row in saved[phase]["model"]["tasks"]}
            self.assertEqual(current[10], previous[10])
            self.assertEqual(current[9], {"workMinutes": 0, "actualWorkMinutes": 0, "percentWorkComplete": 0,
                                         "percentComplete": 0, "actualDates": {"start": None, "finish": None}})
            self.assertEqual(current[12], {**previous[10], "percentComplete": 25})
