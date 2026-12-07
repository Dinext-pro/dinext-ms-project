"""Read the employee's daily capacity after a native assignment is saved."""

from collections import defaultdict
from typing import TypedDict

import frappe
from frappe.model import get_permitted_fields
from frappe.utils import getdate

from dinext_msproject import exchange
from dinext_msproject.api.v1 import _error

_ASSIGNMENT = "Project Workload Assignment"
_CAPACITY_FIELDS = {"task", "user", "date_from", "date_to"}


class DailyExcess(TypedDict):
    date: str
    capacityHours: float
    assignedHours: float
    excessHours: float


class CapacityWarning(TypedDict):
    days: list[DailyExcess]


@frappe.whitelist(methods=["GET"])
def daily_warning(assignment_id: str) -> CapacityWarning | dict[str, str]:
    """Report committed overload for the current assignment's employee and dates."""
    try:
        exchange._identifier(assignment_id, "invalid_assignment_id")
        if "project_workload_assignment" not in frappe.get_installed_apps():
            raise exchange.ExchangeError("assignment_capacity_unavailable", 409)
        assignment = frappe.get_doc(_ASSIGNMENT, assignment_id)
        assignment.check_permission("read")
        assignment.check_permission("write")
        if not _CAPACITY_FIELDS <= set(get_permitted_fields(_ASSIGNMENT, permission_type="read")):
            raise frappe.PermissionError
        task = frappe.get_doc("Task", assignment.task)
        task.check_permission("read")
        frappe.get_doc("Project", task.project).check_permission("read")
        if not assignment.date_from or not assignment.date_to:
            return {"days": []}
        return {"days": _daily_excess(assignment)}
    except (frappe.DoesNotExistError, frappe.PermissionError):
        frappe.clear_messages()
        return _error(exchange.ExchangeError("assignment_not_accessible", 403))
    except exchange.ExchangeError as error:
        return _error(error)


def _daily_excess(assignment) -> list[DailyExcess]:
    from project_workload_assignment.project_workload_assignment.project_workload.core import context_loaders
    from project_workload_assignment.project_workload_assignment.project_workload.core.assignments import (
        fetch_flat_report_assignments,
    )
    from project_workload_assignment.project_workload_assignment.project_workload.core.workload_engine import WorkloadContext

    user = assignment.user
    rows = fetch_flat_report_assignments(assignment.date_from, assignment.date_to, user=user)
    selected = next((row for row in rows if row.name == assignment.name), None)
    if selected is None:
        raise exchange.ExchangeError("assignment_capacity_unavailable", 409)
    users = {user: _employee_calendar(user)}
    projects = context_loaders.load_projects(sorted({row.project for row in rows}))
    holidays, days = context_loaders.load_holiday_data(users, projects)
    context = WorkloadContext(
        users_data=users,
        projects_data=projects,
        working_hours_overrides=context_loaders.load_working_hours_overrides(users, projects),
        holiday_date_sets=days,
        user_absences=context_loaders.load_user_absences([user], min_end_date=min(getdate(row.date_from) for row in rows)),
        monthly_plan_cache=context_loaders.load_monthly_plan_cache(rows),
        holiday_lists_cache=holidays,
    )
    totals = defaultdict(float)
    affected_days = context.compute_assignment_daily_hours(selected)
    for row in rows:
        # Calculate the full interval before selecting days. Fixed hours are distributed over that interval.
        for day, hours in context.compute_assignment_daily_hours(row).items():
            if day in affected_days:
                totals[day] += hours
    result = []
    for day in sorted(totals):
        capacity = context.get_available_hours(day, user, "")
        assigned = totals[day]
        excess = round(assigned - capacity, 6)
        if excess > 0:
            result.append({"date": day, "capacityHours": round(capacity, 6),
                           "assignedHours": round(assigned, 6), "excessHours": excess})
    return result


def _employee_calendar(user: str) -> dict:
    # The authorized assignment fixes the employee. Use their calendar only to
    # compute the aggregate, without granting access to Worker or other projects.
    workers = frappe.get_all("Worker", filters={"wuser": user}, fields=["wholiday_list", "wtimesheet_template"])
    if not workers:
        raise exchange.ExchangeError("assignment_capacity_unavailable", 409)
    worker = workers[-1]
    template = frappe.db.get_value("Timesheet Template", worker.wtimesheet_template,
                                   ["hours_on_date", "tt_working_hours_on_date"], as_dict=True) if worker.wtimesheet_template else {}
    return {"wholiday_list": worker.wholiday_list, **(template or {})}
