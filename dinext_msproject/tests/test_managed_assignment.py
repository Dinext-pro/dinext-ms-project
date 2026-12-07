"""Check that the managed command writes through the native assignment controller."""

import json
import unittest
from datetime import date
from hashlib import sha256
from unittest.mock import patch
from uuid import uuid4

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


@unittest.skipUnless(frappe is not None, "requires a Frappe site")
class TestManagedAssignment(FrappeTestCase):
    def test_writes_an_overload_once_and_records_its_minute_revision(self):
        if "project_workload_assignment" not in frappe.get_installed_apps():
            self.skipTest("requires the Dinext assignment app")
        from frappe.core.doctype.user import user as user_controller

        from dinext_msproject import new_project_import
        from dinext_msproject.api import managed_assignment, managed
        from dinext_msproject.api.assignment_capacity import daily_warning
        from dinext_msproject.exchange import ExchangeError
        from dinext_msproject.frappe_schedule import _read_revision, revision_schedule
        from dinext_msproject.tests.test_assignment_capacity import TestAssignmentCapacity

        fixture = TestAssignmentCapacity()
        day = date(2030, 6, 10)
        project, manager, tasks, role = fixture._fixture(day)
        profile_id = self._publish_profile()
        disabled_id = self._publish_profile(allow_assignments=False)
        schedule_id = self._minute_revision(project, tasks, manager, day, profile_id)
        plan_id = managed.bind(project)["planId"]
        initial = fixture._save(tasks[0], manager, role, day, 6)
        frappe.set_user(manager)
        try:
            snapshot = managed.plan_snapshot(project, plan_id, profile_id)
            profile = snapshot["effectiveProfile"]
            options = managed_assignment.assignment_options(project, plan_id, tasks[1], profile_id)
            binding = options["choices"][0]["resourceBinding"]
            self.assertRegex(binding, r"^[0-9a-f]{64}$")
            self.assertEqual(options, {
                "taskId": tasks[1], "taskUid": 2, "start": f"{day}T09:00:00", "finish": f"{day}T17:00:00",
                "scheduleRevisionId": schedule_id, "baseRevision": snapshot["snapshot"]["revision"],
                "profileHash": profile["profileHash"],
                "choices": [{"resourceUid": 1, "resourceName": "Synthetic assigned worker", "roleId": role,
                             "resourceBinding": binding}],
            })
            self.assertNotIn("assignmentOptions", snapshot)
            cached = managed.plan_snapshot(project, plan_id, profile_id, include_assignment_options=True)
            self.assertEqual({entry["taskId"]: entry for entry in cached["assignmentOptions"]}, {
                task_id: dict(options, taskId=task_id, taskUid=index)
                for index, task_id in enumerate(tasks, 1)
            })
            self.assertNotIn("assignmentOptions",
                             managed.plan_snapshot(project, plan_id, disabled_id, include_assignment_options=True))
            self.assertEqual(managed_assignment.assignment_options(project, plan_id, tasks[1], disabled_id),
                             {"code": "assignment_command_disabled"})
            intent = {
                "schemaVersion": 1, "batchId": str(uuid4()), "opId": str(uuid4()),
                "siteId": snapshot["siteId"], "userId": manager, "planId": plan_id,
                "profileId": profile_id, "profileVersion": profile["profileVersion"], "profileHash": profile["profileHash"],
                "baseRevision": snapshot["snapshot"]["revision"], "scheduleRevisionId": schedule_id,
                "taskId": tasks[1], "roleId": role, "start": f"{day}T09:00:00", "finish": f"{day}T17:00:00",
                "resourceBinding": binding,
                "assignment": {
                    "uniqueId": 2097154, "taskUniqueId": 2, "resourceUniqueId": 1,
                    "units": 4 / 7, "workMinutes": 240, "actualWorkMinutes": 0,
                },
            }
            command = json.dumps(intent)
            disabled = managed.plan_snapshot(project, plan_id, disabled_id)["effectiveProfile"]
            inactive_command = json.dumps({
                **intent, **{key: disabled[key] for key in ("profileId", "profileVersion", "profileHash")},
            })
            self.assertEqual(managed_assignment.apply_assignment(project, inactive_command),
                             {"code": "assignment_command_disabled", "rejectedWithoutWrite": True})
            frappe.set_user("Administrator")
            worker = frappe.db.get_value("Worker", {"wuser": manager})
            with new_project_import.suppress_mail(), patch.object(user_controller, "ask_pass_update"):
                alternate = frappe.get_doc({
                    "doctype": "User", "email": f"msp-alt-{uuid4().hex}@example.invalid",
                    "first_name": "Synthetic assignment recipient", "send_welcome_email": 0,
                }).insert().name
            frappe.db.set_value("Worker", worker, "wuser", alternate, update_modified=False)
            frappe.set_user(manager)
            self.assertEqual(managed_assignment.apply_assignment(project, command),
                             {"code": "assignment_worker_changed", "rejectedWithoutWrite": True})
            frappe.set_user("Administrator")
            frappe.db.set_value("Worker", worker, "wuser", manager, update_modified=False)
            frappe.set_user(manager)
            applied = managed_assignment.apply_assignment(project, command)
            self.assertEqual(applied.get("applied"), 1, applied)
            self.assertEqual(applied["requestSha256"], sha256(command.encode()).hexdigest())
            created = applied["assignment"]
            self.assertEqual((created["assignmentUid"], created["taskUid"], created["resourceUid"]), (2097154, 2, 1))
            updated = managed_assignment.assignment_options(project, plan_id, tasks[1], profile_id)
            self.assertEqual(updated["scheduleRevisionId"], applied["scheduleRevisionId"])
            self.assertEqual(updated["choices"], [])
            refreshed = managed.plan_snapshot(project, plan_id, profile_id, include_assignment_options=True)
            self.assertIn(updated, refreshed["assignmentOptions"])
            self.assertEqual(managed_assignment.apply_assignment(project, command), applied)
            self.assertEqual(managed.receipt(project, plan_id, intent["batchId"]), applied)
            stale_intent = {
                **intent, "batchId": str(uuid4()), "opId": str(uuid4()),
                "assignment": {**intent["assignment"], "units": 0.125, "workMinutes": 60},
            }
            stale = json.dumps(stale_intent)
            self.assertEqual(managed_assignment.apply_assignment(project, stale),
                             {"code": "stale_schedule_revision", "rejectedWithoutWrite": True})
            preview = managed_assignment.assignment_conflict(project, stale)
            self.assertEqual(preview, {
                "batchId": stale_intent["batchId"], "taskId": intent["taskId"], "taskUid": 2, "resourceUid": 1,
                "originalScheduleRevisionId": schedule_id,
                "currentScheduleRevisionId": applied["scheduleRevisionId"], "currentRevision": applied["revision"],
                "originalWorkMinutes": None, "localWorkMinutes": 60, "currentAssignment": created,
                "canUseCurrent": True, "canUseLocal": True,
            })
            frappe.set_user("Administrator")
            frappe.db.set_value("Worker", worker, "wuser", alternate, update_modified=False)
            frappe.set_user(manager)
            try:
                changed_worker = managed_assignment.assignment_conflict(project, stale)
                self.assertEqual(changed_worker, {
                    **preview, "currentAssignment": None, "canUseCurrent": False, "canUseLocal": False,
                })
            finally:
                frappe.set_user("Administrator")
                frappe.db.set_value("Worker", worker, "wuser", manager, update_modified=False)
                frappe.set_user(manager)
            resolution = {
                "scheduleRevisionId": applied["scheduleRevisionId"], "assignmentId": created["assignmentId"],
                "expectedVersion": created["version"], "keepCurrent": True,
            }
            current_choice = {
                **intent, "batchId": str(uuid4()), "opId": str(uuid4()), "resolution": resolution,
            }
            changed_version = json.dumps({
                **current_choice, "resolution": {**resolution, "expectedVersion": "2030-06-10 18:00:00"},
            })
            self.assertEqual(managed_assignment.apply_assignment(project, changed_version),
                             {"code": "assignment_conflict_changed", "rejectedWithoutWrite": True})
            keep_current = json.dumps(current_choice)
            kept = managed_assignment.apply_assignment(project, keep_current)
            self.assertEqual(kept.get("assignment"), created, kept)
            self.assertEqual(kept["scheduleRevisionId"], applied["scheduleRevisionId"])
            self.assertEqual(managed_assignment.apply_assignment(project, keep_current), kept)
            self.assertEqual(managed_assignment.apply_assignment(project, json.dumps({**intent, "start": f"{day}T10:00:00"})),
                             {"code": "batch_id_reused"})
            expected = {"days": [{"date": str(day), "capacityHours": 8, "assignedHours": 10, "excessHours": 2}]}
            self.assertEqual(daily_warning(created["assignmentId"]), expected)
        finally:
            frappe.set_user("Administrator")

        self.assertEqual(frappe.db.count("Project Workload Assignment", {"task": ("in", tasks)}), 2)
        with self.assertRaisesRegex(ExchangeError, "schedule_projection_changed"):
            revision_schedule(project, applied["scheduleRevisionId"])
        frappe.delete_doc("Project Workload Assignment", initial)
        archive, _ = _read_revision(project, applied["scheduleRevisionId"], lock=False)
        self.assertEqual(archive["assignmentBindings"]["2097154"]["assignmentId"], created["assignmentId"])
        self.assertEqual(archive["assignmentBindings"]["2097154"]["version"], created["version"])
        for phase in ("stored", "recalculated"):
            self.assertEqual(archive[phase]["model"]["assignments"], [intent["assignment"]])
            self.assertEqual(archive[phase]["model"]["tasks"][1]["progress"]["workMinutes"], 240)
        self.assertNotIn("assignmentBindings", revision_schedule(project, applied["scheduleRevisionId"]))
        frappe.set_user(manager)
        try:
            keep_local = json.dumps({
                **stale_intent, "batchId": str(uuid4()), "opId": str(uuid4()),
                "resolution": {**resolution, "keepCurrent": False},
            })
            adjusted = managed_assignment.apply_assignment(project, keep_local)
            self.assertEqual(adjusted["assignment"]["assignmentId"], created["assignmentId"], adjusted)
            self.assertEqual(adjusted["assignment"]["workMinutes"], 60)
            self.assertNotEqual(adjusted["assignment"]["version"], created["version"])
            self.assertNotEqual(adjusted["scheduleRevisionId"], applied["scheduleRevisionId"])
            self.assertEqual(managed_assignment.apply_assignment(project, keep_local), adjusted)
            stale_choice = {**current_choice, "batchId": str(uuid4()), "opId": str(uuid4())}
            self.assertEqual(managed_assignment.apply_assignment(project, json.dumps(stale_choice)),
                             {"code": "stale_schedule_revision", "rejectedWithoutWrite": True})
            self.assertEqual(managed.receipt(project, plan_id, stale_choice["batchId"]), {"code": "receipt_missing"})
            reopened = managed_assignment.assignment_conflict(project, stale)
            self.assertEqual(reopened["currentAssignment"], adjusted["assignment"])
            self.assertEqual(reopened["localWorkMinutes"], 60)
        finally:
            frappe.set_user("Administrator")
        updated, _ = _read_revision(project, adjusted["scheduleRevisionId"], lock=False)
        self.assertEqual(frappe.db.count("Project Workload Assignment", {"task": ("in", tasks)}), 1)
        for phase in ("stored", "recalculated"):
            self.assertEqual(updated[phase]["model"]["assignments"], [stale_intent["assignment"]])
            self.assertEqual(updated[phase]["model"]["tasks"][1]["progress"]["workMinutes"], 60)

    def _publish_profile(self, *, allow_assignments=True):
        from dinext_msproject.api import profiles
        from dinext_msproject.tests.test_managed_plan import draft, mapping

        profile_id = uuid4().hex
        profile = draft(mapping("task.title", "subject"))
        profiles.save_draft(profile_id, {
            "label": "Synthetic Project assignment policy", "projectType": None, "isDefault": False,
            "profile": {**profile, "allowAssignments": allow_assignments},
        })
        checked = profiles.preview(profile_id)
        self.assertEqual(checked["issues"], [], checked)
        receipt = profiles.publish(profile_id, str(uuid4()), checked["previewToken"], checked["activeRevision"])
        self.assertIn("profileVersion", receipt, receipt)
        return profile_id

    def _minute_revision(self, project_id, tasks, user_id, day, profile_id):
        import frappe.share

        from dinext_msproject import frappe_schedule
        from dinext_msproject.frappe_store import FrappeExchangeStore
        from dinext_msproject.tests.test_frappe_mpp_import import SOURCE
        from dinext_msproject.tests.test_mpp_schedule import scheduled_plan

        worker = frappe.db.get_value("Worker", {"wuser": user_id})
        frappe.share.add("Worker", worker, user=user_id, read=1, notify=0)
        source = frappe.get_doc({
            "doctype": "File", "file_name": "synthetic-project-assignment.mpp", "content": SOURCE, "is_private": 1,
            "attached_to_doctype": "Project", "attached_to_name": project_id,
        }).insert().name
        exported = scheduled_plan()
        task_ids = {str(index): name for index, name in enumerate(tasks, 1)}
        start, finish = f"{day}T09:00:00", f"{day}T17:00:00"
        for key in ("onOpen", "recalculated"):
            snapshot = exported[key]
            snapshot.update(projectStart=start, projectFinish=finish)
            model = snapshot["model"]
            model.update(assignments=[], dependencies=[],
                         resources=[{"uniqueId": 1, "name": "Synthetic assigned worker", "baseCalendar": "Standard"}])
            for index, (task, position) in enumerate(zip(model["tasks"], snapshot["positions"], strict=True), 1):
                task.update(uniqueId=index, name=frappe.db.get_value("Task", task_ids[str(index)], "subject"),
                            wbs=str(index), outlineLevel=1, manual=True, summary=False, milestone=False)
                task["schedule"].update(start=start, finish=finish, durationMinutes=420)
                task["progress"] = {"workMinutes": 0, "actualWorkMinutes": 0, "percentComplete": 0,
                                    "percentWorkComplete": 0, "actualDates": {"start": None, "finish": None}}
                position.update(taskUniqueId=index, parentUniqueId=None)
        store = FrappeExchangeStore()
        project = store.read_project(project_id)
        schedule = {
            "schemaVersion": 1, "sourceSha256": sha256(SOURCE).hexdigest(), "taskIds": task_ids,
            "profile": {"profileId": profile_id}, "workerBindings": {"1": {"kind": "worker", "workerId": worker.lower()}},
            "stored": exported["onOpen"], "recalculated": exported["recalculated"],
        }
        native = frappe_schedule._check_scope(store, project, task_ids, lock=False)
        return frappe_schedule._insert_revision(
            project_id, source, store.revision(project_id), native, schedule,
        )["scheduleRevisionId"]
