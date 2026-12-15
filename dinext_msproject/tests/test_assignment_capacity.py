"""The managed warning is a fresh, authorized read of a saved assignment."""

import unittest
from datetime import date
from functools import partial
from unittest.mock import patch
from uuid import uuid4

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


@unittest.skipUnless(frappe is not None, "requires a Frappe site")
class TestAssignmentCapacity(FrappeTestCase):
    def test_reads_committed_workload_for_the_assignment_editor(self):
        if "project_workload_assignment" not in frappe.get_installed_apps():
            self.skipTest("requires the Dinext assignment app")
        from dinext_msproject.api.assignment_capacity import daily_warning

        day = date(2030, 6, 10)
        project, manager, tasks, role = self._fixture(day)
        self._save(tasks[0], manager, role, day, 6)
        frappe.set_user(manager)
        try:
            following = self._save(tasks[1], manager, role, day, 2)
            self.assertEqual(daily_warning(following), {"days": []})
            additional = self._save(tasks[2], manager, role, day, 2)
            expected = {"days": [{"date": str(day), "capacityHours": 8, "assignedHours": 10, "excessHours": 2}]}
            self.assertEqual(daily_warning(additional), expected)
            self.assertEqual(daily_warning(following), expected)
        finally:
            frappe.set_user("Administrator")
        self.assertEqual(frappe.db.count("Project Workload Assignment", {"task": ("in", tasks)}), 3)

        frappe.set_user("Guest")
        try:
            self.assertEqual(daily_warning(additional), {"code": "assignment_not_accessible"})
        finally:
            frappe.set_user("Administrator")
        self.assertEqual(frappe.db.get_value("Task", tasks[2], "project"), project)

    def _fixture(self, day):
        import frappe.share
        from frappe.core.doctype.user import user as user_controller

        from dinext_common.workflow_approval import projections
        from dinext_msproject import new_project_import
        from dinext_msproject.tests.test_frappe_mpp_import import _existing_project_fixture, _skip_project_callback

        frappe.set_user("Administrator")
        marker = uuid4().hex
        title = f"Synthetic MS Project capacity {marker}"
        with new_project_import.suppress_mail(), patch.object(user_controller, "ask_pass_update"):
            manager = frappe.get_doc({
                "doctype": "User", "email": f"msp-capacity-{marker}@example.invalid",
                "first_name": "Synthetic MS Project capacity", "send_welcome_email": 0,
                "roles": [{"role": value} for value in ("Dinext_User", "Dinext_Project_Manager", "Projects Manager")],
            }).insert().name
        template = frappe.db.get_value("Timesheet Template", {"hours_on_date": 8})
        holiday = next(row.name for row in frappe.get_all("Holiday List", fields=["name"])
                       if not frappe.db.exists("Holiday", {"parent": row.name, "holiday_date": day}))
        frappe.get_doc({
            "doctype": "Worker", "wuser": manager, "wvalid_from": day,
            "wuser_group": frappe.db.get_value("User Group", {}),
            "wtimesheet_template": template, "wholiday_list": holiday,
        }).insert()
        role = frappe.get_doc({"doctype": "Project Role", "role_name": title, "enabled": 1}).insert().name
        project = new_project_import.prepare(new_project_import.parse_intent({
            "projectName": title, "company": frappe.db.get_value("Company", {"is_group": 0}),
            "projectType": frappe.db.get_value("Project Type", {}),
            "paymentScheme": frappe.db.get_value("Project Payment Scheme", {}),
        }))
        project.expected_start_date = project.expected_end_date = day
        with new_project_import.suppress_mail(), patch.object(
            projections, "repair_round_projections",
            new=partial(_skip_project_callback, projections.repair_round_projections),
        ):
            _existing_project_fixture(project.insert)
        project.append("custom_ts_details", {
            "pt_role": role, "pt_participant": manager, "pt_participant_type": "User",
            "pt_valid_from": day, "pt_valid_for": day, "workload_limit": 100,
        }).insert(ignore_permissions=True)
        frappe.share.add("Project", project.name, user=manager, read=1, write=1, notify=0)
        tasks = []
        for subject in ("Six hours", "At capacity", "Above capacity"):
            task = frappe.get_doc({"doctype": "Task", "project": project.name, "subject": subject,
                                   "exp_start_date": day, "exp_end_date": day}).insert()
            frappe.share.add("Task", task.name, user=manager, read=1, write=1, notify=0)
            tasks.append(task.name)
        return project.name, manager, tasks, role

    @staticmethod
    def _save(task, user, role, day, hours):
        return frappe.get_doc({
            "doctype": "Project Workload Assignment", "task": task, "role": role, "user": user,
            "task_dates": 0, "date_from": day, "date_to": day, "workload": "В рабочих часах", "wl_value": hours,
        }).insert().name
