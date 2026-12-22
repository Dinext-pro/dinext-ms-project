"""Round-trip native calendar results through the managed duration transaction."""

import base64
import hashlib
import json
import unittest
from copy import deepcopy
from unittest.mock import patch
from uuid import uuid4

from dinext_msproject.exchange import ExchangeError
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
class TestManagedDuration(FrappeTestCase):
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
            independent = deepcopy(snapshot["model"]["tasks"][1])
            independent.update(uniqueId=12, name="Отдельная задача", outlineLevel=1, wbs="3")
            snapshot["model"]["tasks"].append(independent)
            snapshot["positions"].append({"taskUniqueId": 12, "rowId": 4, "parentUniqueId": None})
        inputs = {"project_id": self.project, "source_name": "qa-duration.mpp",
                  "source_base64": base64.b64encode(SOURCE).decode(), "extraction": extraction,
                  "profile_id": profile, "compatibility_confirmed": True, "schedule_projection": True}
        preview = mpp.preview_import(**inputs)
        self.assertTrue(preview.get("canCommit"), preview)
        imported = mpp.commit_import(**inputs, preview_token=preview["previewToken"], request_id=str(uuid4()))
        self.assertEqual(imported.get("projectionMode"), "schedule_reference", imported)
        self.revision_id = imported["scheduleRevisionId"]
        self.original = revision_schedule(self.project, self.revision_id)
        self.task_ids = self.original["taskIds"]

    def _publish_profile(self, profile):
        from dinext_msproject.api import profiles

        profile_id = uuid4().hex
        saved = profiles.save_draft(profile_id, {"label": "Synthetic duration test", "projectType": None,
                                                "isDefault": False, "profile": profile})
        self.assertIn("draftRevision", saved, saved)
        checked = profiles.preview(profile_id)
        self.assertFalse(checked["issues"], checked)
        result = profiles.publish(profile_id, str(uuid4()), checked["previewToken"], checked["activeRevision"])
        self.assertIn("profileVersion", result, result)
        return profile_id

    def _intent(self, *, allowed=True):
        from dinext_msproject.api import managed

        profile = draft(mapping("task.title", "subject"))
        if allowed:
            profile["allowDurationChanges"] = True
        profile_id = self._publish_profile(profile)
        plan = managed.plan_snapshot(self.project, self.plan_id, profile_id)
        if allowed:
            self.assertEqual(plan["durationOptions"]["scheduleRevisionId"], self.revision_id, plan)
            self.assertIn(self.task_ids["10"], plan["durationOptions"]["editableTaskIds"])
        else:
            self.assertNotIn("durationOptions", plan)
        changes = []
        dates = {
            9: {"finish": "2027-03-12T14:00:00", "durationMinutes": 1320},
            10: {"finish": "2027-03-11T12:00:00", "durationMinutes": 960},
            11: {"start": "2027-03-11T14:00:00", "finish": "2027-03-12T14:00:00"},
        }
        for row in self.original["recalculated"]["model"]["tasks"]:
            uid = row["uniqueId"]
            if uid in dates:
                changes.append({"taskId": self.task_ids[str(uid)], **row["schedule"], **dates[uid],
                                "percentComplete": row["progress"]["percentComplete"]})
        effective = plan["effectiveProfile"]
        return {
            "schemaVersion": 1, "batchId": str(uuid4()),
            **{field: plan[field] for field in ("planId", "siteId", "userId")},
            **{field: effective[field] for field in ("profileId", "profileVersion", "profileHash")},
            "baseRevision": plan["snapshot"]["revision"], "scheduleRevisionId": self.revision_id,
            "taskId": self.task_ids["10"], "durationMinutes": 960,
            "projectStart": self.original["recalculated"]["projectStart"], "projectFinish": "2027-03-12T14:00:00",
            "changes": changes,
        }

    def _send(self, intent):
        from dinext_msproject.api.managed_duration import apply_duration

        return apply_duration(self.project, json.dumps(intent, separators=(",", ":")))

    def test_updates_native_dates_and_minutes_and_replays_one_receipt(self):
        from dinext_msproject.frappe_schedule import revision_schedule

        intent = self._intent()
        result = self._send(intent)
        self.assertEqual(result.get("applied"), 1, result)
        self.assertEqual(result["requestSha256"], hashlib.sha256(json.dumps(intent, separators=(",", ":")).encode()).hexdigest())
        self.assertEqual(self._send(intent), result)
        self.assertEqual(self._send({**intent, "durationMinutes": 961}), {"code": "batch_id_reused"})
        minutes = revision_schedule(self.project, result["scheduleRevisionId"])
        self.assertEqual(minutes["derivedFromScheduleRevisionId"], self.revision_id)
        self.assertEqual(minutes["sourceRevision"], result["revision"])
        for phase in ("stored", "recalculated"):
            original = self.original[phase]["model"]
            model = minutes[phase]["model"]
            self.assertEqual(model["dependencies"], original["dependencies"])
            self.assertEqual(model["exceptions"], original["exceptions"])
            self.assertEqual(model["weekdays"], original["weekdays"])
            self.assertEqual([row["baseline"] for row in model["tasks"]], [row["baseline"] for row in original["tasks"]])
            self.assertEqual(model["tasks"][1]["schedule"]["durationMinutes"], 960)
            self.assertEqual(model["tasks"][2]["schedule"]["start"], "2027-03-11T14:00:00")
        target = frappe.get_doc("Task", self.task_ids["10"])
        following = frappe.get_doc("Task", self.task_ids["11"])
        self.assertEqual(float(target.expected_time), 16)
        self.assertEqual(str(following.exp_start_date), "2027-03-11")
        self.assertEqual(str(following.exp_end_date), "2027-03-12")

    def test_requires_profile_actor_and_current_versions(self):
        self.assertEqual(self._send(self._intent(allowed=False)), {"code": "duration_change_disabled"})
        intent = self._intent()
        self.assertEqual(self._send({**intent, "userId": "another@example.test"}), {"code": "journal_identity_mismatch"})
        self.assertEqual(self._send({**intent, "scheduleRevisionId": str(uuid4())}), {"code": "stale_schedule_revision"})
        frappe.db.set_value("Task", self.task_ids["11"], "subject", "Edited in Desk")
        self.assertEqual(self._send(intent), {"code": "stale_revision"})

    def test_rejects_unrelated_dates_and_direct_changes_to_a_followers_duration(self):
        intent = self._intent()
        unrelated = self.original["recalculated"]["model"]["tasks"][-1]
        intent["changes"].append({"taskId": self.task_ids["12"], **unrelated["schedule"],
                                  "finish": "2027-03-11T11:00:00",
                                  "percentComplete": unrelated["progress"]["percentComplete"]})
        self.assertEqual(self._send(intent), {"code": "duration_scope_changed"})
        intent["changes"].pop()
        intent["changes"][2]["durationMinutes"] = 481
        self.assertEqual(self._send(intent), {"code": "duration_scope_changed"})

    def test_rejects_unwritable_follower_before_writing_any_task(self):
        from dinext_msproject.frappe_store import FrappeExchangeStore

        intent = self._intent()
        original = FrappeExchangeStore._read_editable_task

        def check(store, project, task_id, fields, *, for_update):
            if task_id == self.task_ids["11"] and "exp_start_date" in fields:
                raise ExchangeError("task_not_editable", 403)
            return original(store, project, task_id, fields, for_update=for_update)

        target = self.task_ids["10"]
        previous = frappe.db.get_value("Task", target, "modified")
        with patch.object(FrappeExchangeStore, "_read_editable_task", new=check):
            self.assertEqual(self._send(intent), {"code": "task_not_editable"})
        self.assertEqual(frappe.db.get_value("Task", target, "modified"), previous)

    def test_minute_only_edit_preserves_exact_minutes_and_native_hours(self):
        from dinext_msproject.frappe_schedule import revision_schedule

        intent = self._intent()
        intent.update(durationMinutes=481, projectFinish=self.original["recalculated"]["projectFinish"])
        _, predecessor, _, _ = self.original["recalculated"]["model"]["tasks"]
        intent["changes"] = [{"taskId": self.task_ids["10"], **predecessor["schedule"],
                              "finish": "2027-03-10T11:01:00", "durationMinutes": 481,
                              "percentComplete": predecessor["progress"]["percentComplete"]}]

        receipt = self._send(intent)

        self.assertIn("scheduleRevisionId", receipt, receipt)
        minute_row = revision_schedule(self.project, receipt["scheduleRevisionId"])["recalculated"]["model"]["tasks"][1]
        self.assertEqual(minute_row["schedule"]["durationMinutes"], 481)
        self.assertAlmostEqual(float(frappe.db.get_value("Task", self.task_ids["10"], "expected_time")), 481 / 60, places=8)
        self.assertEqual(str(frappe.db.get_value("Task", self.task_ids["10"], "exp_end_date")), "2027-03-10")

    def test_reverts_native_writes_if_the_minute_revision_cannot_be_saved(self):
        from dinext_msproject import frappe_schedule
        from dinext_msproject.frappe_store import FrappeExchangeStore

        intent = self._intent()
        target = self.task_ids["10"]
        previous = frappe.db.get_value("Task", target, ("expected_time", "exp_end_date", "modified"))

        def save_revision(*args):
            self.assertEqual(float(frappe.db.get_value("Task", target, "expected_time")), 16)
            raise ExchangeError("injected_revision_failure", 422)

        # Keep the fixture for readback when the endpoint rolls back its transaction.
        savepoint = "duration_before_apply"
        frappe.db.savepoint(savepoint)
        rollback = frappe.db.rollback
        with (patch.object(frappe_schedule, "_save_derived_revision", side_effect=save_revision),
              patch.object(frappe.db, "rollback", side_effect=lambda: rollback(save_point=savepoint))):
            self.assertEqual(self._send(intent), {"code": "injected_revision_failure"})
        self.assertEqual(frappe.db.get_value("Task", target, ("expected_time", "exp_end_date", "modified")), previous)
        self.assertIsNone(FrappeExchangeStore().find_receipt(self.project, intent["batchId"]))
        self.assertEqual(frappe_schedule.current_schedule_revision_id(self.project, intent["baseRevision"]), self.revision_id)

    def test_conflict_offers_the_authoritative_minutes_and_verified_current_file(self):
        from dinext_msproject import frappe_schedule
        from dinext_msproject.api import automatic_mpp_export, journal_oauth, managed_duration_conflict, mpp_export
        from dinext_msproject.frappe_store import FrappeExchangeStore

        intent = self._intent()
        other = deepcopy(intent)
        other.update(batchId=str(uuid4()), durationMinutes=720)
        other["changes"][1]["durationMinutes"] = 720
        confirmed = self._send(other)
        self.assertIn("scheduleRevisionId", confirmed, confirmed)
        command = json.dumps(intent, separators=(",", ":"))
        account = {"siteId": frappe.local.site, "userId": frappe.session.user}
        request_id = str(uuid4())
        export_id = "a" * 64
        current = confirmed["scheduleRevisionId"]
        state = {"project_id": self.project, "plan_id": self.plan_id, "schedule_revision_id": current,
                 "source_revision": confirmed["revision"], "export_id": export_id}
        with patch.object(journal_oauth, "account", return_value=account):
            preview = managed_duration_conflict.preview(self.project, command)
            self.assertEqual(preview["localMinutes"], 960)
            self.assertEqual(preview["currentMinutes"], 720)
            self.assertEqual(preview["originalScheduleRevisionId"], self.revision_id)
            self.assertEqual(preview["currentScheduleRevisionId"], current)
            self.assertTrue(preview["canUseLocal"])
            with (patch.object(managed_duration_conflict, "require_probe"),
                  patch.object(mpp_export, "_start_schedule_export", return_value={"exportId": export_id}) as exported,
                  patch.object(automatic_mpp_export, "_enqueue_unfinished") as enqueue):
                stale = managed_duration_conflict.prepare(self.project, command, self.revision_id, request_id)
                self.assertEqual(stale, {"code": "duration_conflict_changed"})
                exported.assert_not_called()
                result = managed_duration_conflict.prepare(self.project, command, current, request_id)
                self.assertEqual(result, {"exportId": export_id, "scheduleRevisionId": current,
                                          "sourceRevision": confirmed["revision"]})
                exported.assert_called_once_with(self.project, request_id, current, confirmed["revision"], None,
                                                 protected_internal=True, automatic=True, reuse_automatic=True)
                enqueue.assert_called_once_with(export_id, "internal-export", wait_for_project=True)

            saved_schedule = frappe_schedule.revision_schedule(self.project, current, require_task_export=True)
            stored = {"schedule": {"projectId": self.project, "revisionId": current, "scheduleHash": saved_schedule["scheduleHash"]},
                      "sourceRevision": confirmed["revision"]}
            digest = "b" * 64
            with (patch.object(mpp_export, "_verified_job", return_value=stored),
                  patch.object(managed_duration_conflict, "_artifact_digest", return_value=digest),
                  patch.object(automatic_mpp_export, "_verification_state", return_value="ready")):
                self.assertEqual(managed_duration_conflict.status(**state), {"state": "ready", "artifactSha256": digest})
                saved_project = stored["schedule"]["projectId"]
                stored["schedule"]["projectId"] = "another-project"
                self.assertEqual(managed_duration_conflict.status(**state), {"code": "export_not_found"})
                stored["schedule"]["projectId"] = saved_project
                frappe.db.set_value("Project", self.project, "project_name", "Changed since verification")
                self.assertEqual(FrappeExchangeStore().revision(self.project), state["source_revision"])
                self.assertEqual(managed_duration_conflict.status(**state), {"code": "duration_conflict_changed"})

    def test_conflict_preview_requires_personal_oauth_and_rejects_applied_commands(self):
        from dinext_msproject.api import journal_oauth, managed_duration_conflict

        intent = self._intent()
        command = json.dumps(intent, separators=(",", ":"))
        with patch.object(journal_oauth, "account", return_value={"code": "journal_oauth_required"}):
            self.assertEqual(managed_duration_conflict.preview(self.project, command), {"code": "journal_oauth_required"})
        account = {"siteId": frappe.local.site, "userId": frappe.session.user}
        with patch.object(journal_oauth, "account", return_value=account):
            self.assertEqual(managed_duration_conflict.preview(self.project, command), {"code": "duration_conflict_unavailable"})
            forged = json.dumps({**intent, "userId": "somebody-else@example.test"})
            self.assertEqual(managed_duration_conflict.preview(self.project, forged), {"code": "journal_identity_mismatch"})
            receipt = self._send(intent)
            self.assertEqual(receipt.get("applied"), 1, receipt)
            self.assertEqual(managed_duration_conflict.preview(self.project, command), {"code": "duration_conflict_already_applied"})
