"""Check that the managed command writes through the native assignment controller."""

import json
import unittest
from datetime import date
from hashlib import sha256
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
            self.assertEqual(options, {
                "taskId": tasks[1], "taskUid": 2, "start": f"{day}T09:00:00", "finish": f"{day}T17:00:00",
                "scheduleRevisionId": schedule_id, "baseRevision": snapshot["snapshot"]["revision"],
                "profileHash": profile["profileHash"],
                "choices": [{"resourceUid": 1, "resourceName": "Synthetic assigned worker", "roleId": role}],
            })
            self.assertEqual(managed_assignment.assignment_options(project, plan_id, tasks[1], disabled_id),
                             {"code": "assignment_command_disabled"})
            intent = {
                "schemaVersion": 1, "batchId": str(uuid4()), "opId": str(uuid4()),
                "siteId": snapshot["siteId"], "userId": manager, "planId": plan_id,
                "profileId": profile_id, "profileVersion": profile["profileVersion"], "profileHash": profile["profileHash"],
                "baseRevision": snapshot["snapshot"]["revision"], "scheduleRevisionId": schedule_id,
                "taskId": tasks[1], "roleId": role, "start": f"{day}T09:00:00", "finish": f"{day}T17:00:00",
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
                             {"code": "assignment_command_disabled"})
            applied = managed_assignment.apply_assignment(project, command)
            self.assertEqual(applied.get("applied"), 1, applied)
            self.assertEqual(applied["requestSha256"], sha256(command.encode()).hexdigest())
            created = applied["assignment"]
            self.assertEqual((created["assignmentUid"], created["taskUid"], created["resourceUid"]), (2097154, 2, 1))
            updated = managed_assignment.assignment_options(project, plan_id, tasks[1], profile_id)
            self.assertEqual(updated["scheduleRevisionId"], applied["scheduleRevisionId"])
            self.assertEqual(updated["choices"], [])
            self.assertEqual(managed_assignment.apply_assignment(project, command), applied)
            self.assertEqual(managed.receipt(project, plan_id, intent["batchId"]), applied)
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
            "profile": {"profileId": profile_id}, "workerBindings": {"1": {"kind": "worker", "workerId": worker}},
            "stored": exported["onOpen"], "recalculated": exported["recalculated"],
        }
        native = frappe_schedule._check_scope(store, project, task_ids, lock=False)
        return frappe_schedule._insert_revision(
            project_id, source, store.revision(project_id), native, schedule,
        )["scheduleRevisionId"]
